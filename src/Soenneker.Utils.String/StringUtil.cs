using System.Text.Json.Serialization.Metadata;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Contracts;
using System.Reflection;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web;
using Microsoft.Extensions.Logging;
using Soenneker.Extensions.NameValueCollection;
using Soenneker.Extensions.String;
using Soenneker.Utils.Json;
using Soenneker.Utils.PooledStringBuilders;
using Soenneker.Utils.String.Abstract;

namespace Soenneker.Utils.String;

/// <inheritdoc cref="IStringUtil" />
public sealed class StringUtil : IStringUtil
{
    /// <summary>
    /// For combining any number of strings with a ':' character between them. Will filter out null or empty strings.
    /// </summary>
    /// <returns>An empty string if all of the keys are null or empty.</returns>
    [Pure]
    public static string ToCombinedId(params string?[] keys) => ToCombinedId(keys.AsSpan());

    /// <summary>Joins nonempty keys with a colon.</summary>
    [Pure]
    public static string ToCombinedId(params ReadOnlySpan<string?> keys)
    {
        if (keys.IsEmpty)
            return string.Empty;

        string? first = null;
        int length = 0;
        foreach (string? key in keys)
        {
            if (string.IsNullOrEmpty(key))
                continue;

            length = checked(length + key.Length + (first is null ? 0 : 1));
            first ??= key;
        }

        if (first is null)
            return string.Empty;
        if (length == first.Length)
            return first;

        return string.Create(length, keys, static (destination, parts) =>
        {
            int offset = 0;
            foreach (string? part in parts)
            {
                if (string.IsNullOrEmpty(part))
                    continue;

                if (offset != 0)
                    destination[offset++] = ':';
                part.AsSpan().CopyTo(destination[offset..]);
                offset += part.Length;
            }
        });
    }

    /// <summary>
    /// Retrieves the value of a query parameter from the specified URL.
    /// </summary>
    /// <returns>The first matching decoded value, or null when the parameter is absent.</returns>
    [Pure]
    public static string? GetQueryParameter(string? url, string? name)
    {
        if (url.IsNullOrEmpty() || name.IsNullOrEmpty())
            return null;

        int queryStartIndex = url.AsSpan().IndexOfAny('?', '#');
        if (queryStartIndex < 0 || url[queryStartIndex] != '?')
            return null;

        ReadOnlySpan<char> query = url.AsSpan(queryStartIndex + 1);
        int fragmentStart = query.IndexOf('#');
        if (fragmentStart >= 0)
            query = query[..fragmentStart];


        while (!query.IsEmpty)
        {
            // segment is [0..&] or remainder
            int amp = query.IndexOf('&');
            ReadOnlySpan<char> segment = amp >= 0 ? query.Slice(0, amp) : query;
            query = amp >= 0 ? query.Slice(amp + 1) : ReadOnlySpan<char>.Empty;

            if (segment.IsEmpty)
                continue;

            int eq = segment.IndexOf('=');
            if (eq < 0)
            {
                // key-only segments like "?foo&bar=baz"
                if (QueryNameMatches(segment, name))
                    return string.Empty;

                continue;
            }

            ReadOnlySpan<char> key = segment.Slice(0, eq);
            if (!QueryNameMatches(key, name))
                continue;

            ReadOnlySpan<char> value = segment.Slice(eq + 1);
            return DecodeQueryComponentIfNeeded(value);
        }

        return null;
    }

    /// <summary>
    /// Retrieves the query parameters from the specified URL.
    /// </summary>
    /// <returns>The decoded parameters, or null when the URL has no query parameters.</returns>
    [Pure]
    public static Dictionary<string, string>? GetQueryParameters(string? url)
    {
        if (url.IsNullOrEmpty())
            return null;

        if (!url.Contains('?') || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return null;

        string query = uri.Query;
        if (query.Length <= 1) // empty or "?"
            return null;

        ReadOnlySpan<char> span = query.AsSpan(1); // skip '?'

        int estimated = Math.Min(256, span.Count('&') + 1);
        var result = new Dictionary<string, string>(estimated, StringComparer.Ordinal);

        while (!span.IsEmpty)
        {
            int amp = span.IndexOf('&');
            ReadOnlySpan<char> segment = amp >= 0 ? span.Slice(0, amp) : span;
            span = amp >= 0 ? span.Slice(amp + 1) : ReadOnlySpan<char>.Empty;

            if (segment.IsEmpty)
                continue;

            int eq = segment.IndexOf('=');

            ReadOnlySpan<char> keySpan;
            ReadOnlySpan<char> valSpan;

            if (eq < 0)
            {
                // key-only
                keySpan = segment;
                valSpan = ReadOnlySpan<char>.Empty;
            }
            else
            {
                keySpan = segment.Slice(0, eq);
                valSpan = segment.Slice(eq + 1);
            }

            // Decode only if needed to avoid allocation + Uri.UnescapeDataString overhead.
            string key = DecodeQueryComponentIfNeeded(keySpan);
            ref string? value = ref CollectionsMarshal.GetValueRefOrAddDefault(result, key, out bool exists);
            if (!exists)
                value = DecodeQueryComponentIfNeeded(valSpan);
        }

        return result.Count != 0 ? result : null;
    }

    /// <summary>
    /// Binds URL query-string values to an object by constructing JSON and deserializing it.
    /// </summary>
    /// <typeparam name="T">The delegate result type.</typeparam>
    /// <param name="queryString">The URL query string.</param>
    /// <param name="logger">An optional logger for recoverable failures.</param>
    /// <returns>The bound object, or null on conversion failure.</returns>
    /// <param name="typeInfo">Source-generated JSON metadata and serialization options for the value.</param>
    public static T? ParseQueryStringUsingJson<T>(string queryString, JsonTypeInfo<T> typeInfo, ILogger? logger = null) where T : new()
    {
        try
        {
            ArgumentNullException.ThrowIfNull(queryString);
            Span<QueryPart> parts = stackalloc QueryPart[16];
            int count = SplitSimpleQuery(queryString, parts);
            Dictionary<string, string> dict;
            if (count < 0)
                dict = HttpUtility.ParseQueryString(queryString).ToDictionary();
            else
            {
                dict = new Dictionary<string, string>(count, StringComparer.Ordinal);
                foreach (ref readonly QueryPart part in parts[..count])
                {
                    if (part.IsDuplicate)
                        continue;

                    string value = ReadQueryValue(queryString, parts, part);
                    if (value.Length != 0)
                        dict.Add(queryString[part.Start..part.EqualsIndex], value);
                }
            }

            byte[] json = JsonUtil.SerializeToUtf8Bytes(dict, LibraryJsonContext.Get<Dictionary<string, string>>());
            return JsonUtil.Deserialize<T>(json, typeInfo);
        }
        catch (Exception e)
        {
            logger?.LogError(e, "Error parsing query using JSON");
            return default;
        }
    }

    public T ParseQueryString<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] T>(string queryString) where T : new()
    {
        queryString.ThrowIfNullOrEmpty();

        Span<QueryPart> parts = stackalloc QueryPart[16];
        int count = SplitSimpleQuery(queryString, parts);
        NameValueCollection? parameters = count < 0 ? HttpUtility.ParseQueryString(queryString) : null;

        // Use one box for the lifetime of a struct model so setters update the same instance.
        object model = new T()!;
        Dictionary<string, PropertyInfo> properties = QueryStringPropertyMap<T>.Value;
        if (parameters is null)
        {
            var lookup = properties.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (ref readonly QueryPart part in parts[..count])
            {
                if (!part.IsDuplicate && lookup.TryGetValue(queryString.AsSpan(part.Start, part.EqualsIndex - part.Start), out PropertyInfo? property))
                {
                    ReadOnlySpan<char> raw = queryString.AsSpan(part.EqualsIndex + 1, part.End - part.EqualsIndex - 1);
                    if (part.Next < 0 && !raw.ContainsAny('%', '+') && System.Text.Ascii.IsValid(raw))
                        SetQueryProperty(model, property, raw);
                    else
                        SetQueryProperty(model, property, ReadQueryValue(queryString, parts, part));
                }
            }
        }
        else
        {
            for (int i = 0; i < parameters.Count; i++)
            {
                if (parameters.GetKey(i) is string key && properties.TryGetValue(key, out PropertyInfo? property) && parameters.Get(i) is string value)
                    SetQueryProperty(model, property, value);
            }
        }

        return (T)model;
    }

    private static void SetQueryProperty(object model, PropertyInfo property, string value) =>
        SetQueryProperty(model, property, value.AsSpan(), value);

    private static void SetQueryProperty(object model, PropertyInfo property, ReadOnlySpan<char> value, string? decoded = null)
    {
        Type? underlying = Nullable.GetUnderlyingType(property.PropertyType);
        Type type = underlying ?? property.PropertyType;
        object? converted = underlying is not null && value.Length == 0 ? null :
            type == typeof(string) ? decoded ?? value.ToString() :
            type == typeof(int) ? int.Parse(value, CultureInfo.InvariantCulture) :
            type == typeof(long) ? long.Parse(value, CultureInfo.InvariantCulture) :
            type == typeof(decimal) ? decimal.Parse(value, CultureInfo.InvariantCulture) :
            type == typeof(bool) ? bool.Parse(value) :
            type == typeof(Guid) ? Guid.Parse(value) :
            type.IsEnum ? Enum.Parse(type, value, ignoreCase: true) :
            Convert.ChangeType(decoded ?? value.ToString(), type, CultureInfo.InvariantCulture);

        property.SetValue(model, converted);
    }

    // Validate before running any setters. HttpUtility merges repeated names case-insensitively.
    private static int SplitSimpleQuery(ReadOnlySpan<char> query, Span<QueryPart> parts)
    {
        int count = 0;
        int start = query.StartsWith('?') ? 1 : 0;
        while (start < query.Length)
        {
            if (count == parts.Length)
                return -1;

            int length = query[start..].IndexOf('&');
            int end = length < 0 ? query.Length : start + length;
            int keyLength = query[start..end].IndexOf('=');
            if (keyLength <= 0)
                return -1;

            ReadOnlySpan<char> key = query.Slice(start, keyLength);
            if (!System.Text.Ascii.IsValid(key) || key.ContainsAny('%', '+'))
                return -1;

            bool duplicate = false;
            for (int i = count - 1; i >= 0; i--)
            {
                ref QueryPart previous = ref parts[i];
                if (!key.Equals(query[previous.Start..previous.EqualsIndex], StringComparison.OrdinalIgnoreCase))
                    continue;

                previous.Next = count;
                duplicate = true;
                break;
            }

            parts[count++] = new QueryPart(start, start + keyLength, end, duplicate);
            if (length < 0)
                break;

            start = end + 1;
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string ReadQueryValue(string query, ReadOnlySpan<QueryPart> parts, QueryPart part)
    {
        ReadOnlySpan<char> value = query.AsSpan(part.EqualsIndex + 1, part.End - part.EqualsIndex - 1);
        if (part.Next < 0)
            return DecodeFormValue(value);

        var builder = new PooledStringBuilder(stackalloc char[128]);
        try
        {
            while (true)
            {
                AppendFormValue(ref builder, value);
                if (part.Next < 0)
                    return builder.ToString();

                builder.Append(',');
                part = parts[part.Next];
                value = query.AsSpan(part.EqualsIndex + 1, part.End - part.EqualsIndex - 1);
            }
        }
        finally
        {
            builder.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AppendFormValue(ref PooledStringBuilder builder, ReadOnlySpan<char> value)
    {
        if (!System.Text.Ascii.IsValid(value))
        {
            builder.Append(HttpUtility.UrlDecode(value.ToString()));
            return;
        }

        int escape = value.IndexOfAny('%', '+');
        if (escape < 0)
            builder.Append(value);
        else if (value[escape] == '+' && !value[(escape + 1)..].Contains('%'))
            value.Replace(builder.AppendSpan(value.Length), '+', ' ');
        else if (value.Length <= 65536)
            AppendEscapedValue(ref builder, value);
        else
            builder.Append(HttpUtility.UrlDecode(value.ToString()));
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AppendEscapedValue(ref PooledStringBuilder builder, ReadOnlySpan<char> value)
    {
        byte[]? rented = null;
        Span<byte> bytes = value.Length <= 512 ? stackalloc byte[value.Length] : (rented = ArrayPool<byte>.Shared.Rent(value.Length));
        int written = 0;
        try
        {
            if (!TryDecodeFormBytes(value, bytes, out written))
            {
                builder.Append(HttpUtility.UrlDecode(value.ToString()));
                return;
            }

            // UTF-8 decoding produces at most one UTF-16 code unit per input byte.
            int chars = System.Text.Encoding.UTF8.GetChars(bytes[..written], builder.AppendSpan(written));
            builder.Shrink(written - chars);
        }
        finally
        {
            if (rented is not null)
            {
                CryptographicOperations.ZeroMemory(bytes[..written]);
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static string DecodeFormValue(ReadOnlySpan<char> value) =>
        System.Text.Ascii.IsValid(value) ? DecodeQueryComponentIfNeeded(value) : HttpUtility.UrlDecode(value.ToString());

    public string? GetDomainFromEmail(string address)
    {
        if (string.IsNullOrEmpty(address))
            return null;

        int lastIndex = address.LastIndexOf('@');
        if ((uint)lastIndex < (uint)(address.Length - 1) && lastIndex > 0)
            return address.AsSpan(lastIndex + 1)
                          .ToString();

        return null;
    }

    /// <summary>
    /// Extracts URLs from the given value.
    /// </summary>
    /// <returns>Extracts URLs from the given value.</returns>
    [Pure]
    public static List<string>? ExtractUrls(string? value)
    {
        if (value.IsNullOrWhiteSpace())
            return null;

        Regex regex = RegexCollection.RegexCollection.Url();

        List<string>? urls = null;

        foreach (ValueMatch match in regex.EnumerateMatches(value))
        {
            urls ??= new List<string>(4);
            urls.Add(value.Substring(match.Index, match.Length));
        }

        return urls;
    }

    /// <summary>
    /// Similar to logging strings:
    /// <code>logger.log("{variable} is a prime number", 2);</code> "2 is a prime number"
    /// </summary>
    /// <returns>Similar to logging strings: <code>logger.log("{variable} is a prime number", 2);</code> "2 is a prime number".</returns>
    [Pure]
    [return: NotNullIfNotNull("str")]
    public static string? BuildStringFromTemplate(string? str, params object?[]? values) =>
        BuildStringFromTemplate(str, new ReadOnlySpan<object?>(values));

    /// <summary>Replaces placeholders in order, skipping null values and preserving unmatched placeholders.</summary>
    [Pure]
    [return: NotNullIfNotNull("str")]
    public static string? BuildStringFromTemplate(string? str, params ReadOnlySpan<object?> values)
    {
        if (str is null || values.IsEmpty)
            return str;

        ReadOnlySpan<char> remaining = str;
        int open = remaining.IndexOf('{');
        if (open < 0)
            return str;

        if (values.Length == 1)
            return ReplaceSingle(str, open, values[0]);

        using var sb = new PooledStringBuilder(stackalloc char[256]);
        Span<char> formatted = stackalloc char[64];
        foreach (object? value in values)
        {
            if (value is null)
                continue;

            int close = remaining[(open + 1)..].IndexOf('}');
            if (close < 0)
                break;

            sb.Append(remaining[..open]);
            sb.Append(FormatTemplateValue(value, formatted));
            remaining = remaining[(open + close + 2)..];
            open = remaining.IndexOf('{');
            if (open < 0)
                break;
        }

        if (remaining.Length == str.Length)
            return str;

        sb.Append(remaining);
        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string ReplaceSingle(string template, int open, object? value)
    {
        if (value is null)
            return template;

        int close = template.AsSpan(open + 1).IndexOf('}');
        if (close < 0)
            return template;

        Span<char> formatted = stackalloc char[64];
        return string.Concat(template.AsSpan(0, open), FormatTemplateValue(value, formatted), template.AsSpan(open + close + 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<char> FormatTemplateValue(object value, Span<char> formatted) =>
        value is int or long or uint or ulong or decimal or Guid &&
        ((ISpanFormattable)value).TryFormat(formatted, out int written, default, null)
            ? formatted[..written]
            : value.ToString().AsSpan();

    /// <summary>
    /// Decodes Base64-encoded JSON and deserializes it to the requested type.
    /// </summary>
    /// <typeparam name="T">The delegate result type.</typeparam>
    /// <param name="base64">Base64 text containing UTF-8 JSON.</param>
    /// <returns>The deserialized object, or null when the JSON value is null.</returns>
    /// <param name="typeInfo">Source-generated JSON metadata and serialization options for the value.</param>
    public static T? ConvertBase64JsonToObject<T>(string base64, JsonTypeInfo<T> typeInfo)
    {
        if (string.IsNullOrWhiteSpace(base64))
            throw new ArgumentException("Base64 string is null or empty.", nameof(base64));

        // Convert.FromBase64String allocates a new byte[] every time.
        // Use ArrayPool + TryFromBase64String to reduce GC pressure.
        int maxLen = (base64.Length / 4 + 1) * 3;
        byte[]? rented = null;
        Span<byte> buffer = maxLen <= 1024 ? stackalloc byte[maxLen] : (rented = ArrayPool<byte>.Shared.Rent(maxLen)).AsSpan(0, maxLen);

        try
        {
            if (!Convert.TryFromBase64String(base64, buffer, out int bytesWritten))
                throw new FormatException("The Base64 string is not in a valid format.");

            return JsonUtil.Deserialize<T>(buffer[..bytesWritten], typeInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool QueryNameMatches(ReadOnlySpan<char> key, string name) =>
        key.ContainsAny('%', '+') ? EscapedNameMatches(key, name) : key.SequenceEqual(name);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool EscapedNameMatches(ReadOnlySpan<char> key, string name)
    {
        if (key.Length > 256 || !System.Text.Ascii.IsValid(key))
            return string.Equals(DecodeQueryComponentIfNeeded(key), name, StringComparison.Ordinal);

        Span<byte> bytes = stackalloc byte[256];
        if (!TryDecodeFormBytes(key, bytes, out int written))
            return string.Equals(HttpUtility.UrlDecode(key.ToString()), name, StringComparison.Ordinal);

        if (written < name.Length)
            return false;

        if (System.Text.Ascii.IsValid(bytes[..written]))
            return System.Text.Ascii.Equals(bytes[..written], name);

        Span<char> chars = stackalloc char[256];
        int length = System.Text.Encoding.UTF8.GetChars(bytes[..written], chars);
        return chars[..length].SequenceEqual(name);
    }

    private static int HexValue(char c)
    {
        int digit = c - '0';
        if ((uint)digit <= 9)
            return digit;

        int letter = (c | 0x20) - 'a';
        return (uint)letter <= 5 ? letter + 10 : -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool TryDecodeFormBytes(ReadOnlySpan<char> component, Span<byte> bytes, out int written)
    {
        written = 0;
        for (int i = 0; i < component.Length; i++)
        {
            char c = component[i];
            if (c != '%')
            {
                bytes[written++] = (byte)(c == '+' ? ' ' : c);
                continue;
            }

            if (component.Length - i < 3)
                return false;

            int high = HexValue(component[++i]);
            int low = HexValue(component[++i]);
            if ((high | low) < 0)
                return false;

            bytes[written++] = (byte)((high << 4) | low);
        }

        return true;
    }

    private static string DecodeQueryComponentIfNeeded(ReadOnlySpan<char> component)
    {
        int escape = component.IndexOfAny('%', '+');
        if (escape < 0)
            return component.ToString();

        if (component[escape] == '+' && !component[(escape + 1)..].Contains('%') && System.Text.Ascii.IsValid(component))
            return string.Create(component.Length, component, static (destination, source) => source.Replace(destination, '+', ' '));

        if (component.Length <= 65536 && System.Text.Ascii.IsValid(component))
            return DecodeAsciiFormComponent(component);

        return HttpUtility.UrlDecode(component.ToString()) ?? string.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static string DecodeAsciiFormComponent(ReadOnlySpan<char> component)
    {
        byte[]? rented = null;
        Span<byte> bytes = component.Length <= 512 ? stackalloc byte[component.Length] : (rented = ArrayPool<byte>.Shared.Rent(component.Length));
        int written = 0;
        try
        {
            return TryDecodeFormBytes(component, bytes, out written)
                ? System.Text.Encoding.UTF8.GetString(bytes[..written])
                : HttpUtility.UrlDecode(component.ToString());
        }
        finally
        {
            if (rented is not null)
            {
                CryptographicOperations.ZeroMemory(bytes[..written]);
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
