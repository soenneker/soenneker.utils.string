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
using Soenneker.Extensions.Enumerable;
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
    public static string ToCombinedId(params string?[] keys)
    {
        if (keys.IsNullOrEmpty())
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

        // Avoid exception cost
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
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
            // This path is fundamentally allocation-heavy (NVC -> Dictionary -> JSON -> model).
            // Keeping behavior, but tightened a bit.
            NameValueCollection queryParameters = HttpUtility.ParseQueryString(queryString);

            Dictionary<string, string> dict = queryParameters.ToDictionary();

            string? json = JsonUtil.Serialize(dict, LibraryJsonContext.Get<Dictionary<string, string>>());
            if (json is null)
            {
                logger?.LogError("Error serializing query parameters");
                return default;
            }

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

        NameValueCollection queryParameters = HttpUtility.ParseQueryString(queryString);

        // Use one box for the lifetime of a struct model so setters update the same instance.
        object model = new T()!;

        Dictionary<string, PropertyInfo> properties = QueryStringPropertyMap<T>.Value;

        for (int i = 0; i < queryParameters.Count; i++)
        {
            string? key = queryParameters.GetKey(i);
            if (key is null || !properties.TryGetValue(key, out PropertyInfo? property))
                continue;

            string? value = queryParameters.Get(i);
            if (value is null)
                continue;

            Type? underlying = Nullable.GetUnderlyingType(property.PropertyType);
            Type type = underlying ?? property.PropertyType;
            object? converted = underlying is not null && value.Length == 0 ? null :
                type == typeof(Guid) ? Guid.Parse(value) :
                type.IsEnum ? Enum.Parse(type, value, ignoreCase: true) :
                Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
            property.SetValue(model, converted);
        }

        return (T)model;
    }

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
    public static string? BuildStringFromTemplate(string? str, params object?[]? values)
    {
        if (str is null)
            return null;

        if (values.IsNullOrEmpty())
            return str;

        // Single-pass builder; avoids repeated Remove/Insert allocations.
        ReadOnlySpan<char> input = str.AsSpan();

        var valueIndex = 0;
        var pos = 0;

        // Quick scan: if no '{', return original
        if (input.IndexOf('{') < 0)
            return str;

        using var sb = new PooledStringBuilder(str.Length + 16);

        while (pos < input.Length)
        {
            int open = input.Slice(pos)
                            .IndexOf('{');
            if (open < 0)
            {
                sb.Append(input.Slice(pos));
                break;
            }

            open += pos;

            int close = input.Slice(open + 1)
                             .IndexOf('}');
            if (close < 0)
            {
                // no closing brace; append rest
                sb.Append(input.Slice(pos));
                break;
            }

            close += open + 1;

            // append text before '{'
            sb.Append(input.Slice(pos, open - pos));

            // placeholder token includes braces: {token}
            ReadOnlySpan<char> placeholder = input.Slice(open, close - open + 1);

            if ((uint)valueIndex < (uint)values.Length)
            {
                object? obj = null;

                while ((uint)valueIndex < (uint)values.Length)
                {
                    obj = values[valueIndex++];
                    if (obj is not null)
                        break;
                }

                if (obj is not null)
                {
                    sb.Append(obj.ToString());
                }
                else
                {
                    // no remaining non-null values
                    sb.Append(placeholder);
                }
            }
            else
            {
                // Not enough values -> keep placeholder (matches your remarks)
                sb.Append(placeholder);
            }

            pos = close + 1;
        }

        return sb.ToString();
    }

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
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxLen);

        try
        {
            if (!Convert.TryFromBase64String(base64, rented, out int bytesWritten))
                throw new FormatException("The Base64 string is not in a valid format.");

            return JsonUtil.Deserialize<T>(new ReadOnlySpan<byte>(rented, 0, bytesWritten), typeInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rented.AsSpan(0, maxLen));
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool QueryNameMatches(ReadOnlySpan<char> key, string name) =>
        key.ContainsAny('%', '+')
            ? string.Equals(DecodeQueryComponentIfNeeded(key), name, StringComparison.Ordinal)
            : key.SequenceEqual(name);

    private static string DecodeQueryComponentIfNeeded(ReadOnlySpan<char> component) =>
        component.ContainsAny('%', '+') ? HttpUtility.UrlDecode(component.ToString()) ?? string.Empty : component.ToString();
}
