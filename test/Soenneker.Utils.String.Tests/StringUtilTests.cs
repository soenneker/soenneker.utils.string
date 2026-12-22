using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;
using Soenneker.Utils.String.Abstract;
using Soenneker.Utils.String.Tests.Dtos;


namespace Soenneker.Utils.String.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class StringUtilTests : HostedUnitTest
{
    [Test]
    public void Repeated_values_match_form_decoding_across_buffer_boundaries()
    {
        foreach (int length in new[] { 0, 127, 512, 513, 65536, 65537 })
        {
            string value = new string('a', length);
            string query = $"Param1={value}%C3%A9&param1=%F0%9F%8C%90&PARAM1=x+y&Param1=%u0041&Param1=%ff&Param1=&Param1=%GG";
            string? expected = System.Web.HttpUtility.ParseQueryString(query)["Param1"];
            _util.ParseQueryString<QueryDto>(query).Param1.Should().Be(expected);
            StringUtil.ParseQueryStringUsingJson(query, QueryTestContext.Default.QueryDto)!.Param1.Should().Be(expected);
        }
    }

    [Test]
    public void Query_binding_groups_repeated_keys_before_setting_properties()
    {
        var result = _util.ParseQueryString<QueryDto>("?Param1=&Param2=3&param1=a%2Cb&Param1=c+d&PARAM1=");
        result.Param1.Should().Be(",a,b,c d,");
        result.Param2.Should().Be(3);
    }

    [Test]
    public void Query_binding_preserves_encoded_names_and_large_queries()
    {
        _util.ParseQueryString<QueryDto>("%50aram1=%u0041&Param1=%2B").Param1.Should().Be("A,+");
        string query = string.Concat(Enumerable.Repeat("Param1=x&", 16)) + "Param1=last";
        _util.ParseQueryString<QueryDto>(query).Param1.Should().Be(string.Concat(Enumerable.Repeat("x,", 16)) + "last");
    }

    [Test]
    public void Query_lookup_matches_form_decoding_for_utf8_and_malformed_escapes()
    {
        foreach (string value in new[] { "%F0%9F%8C%90", "%C3%A9+%2B", "%ff", "%u0020", "%A", "%GG", "%00" })
            StringUtil.GetQueryParameter("?k=" + value, "k").Should().Be(System.Web.HttpUtility.UrlDecode(value));
    }

    [Test]
    public void Json_query_binding_skips_empty_values_and_merges_repeated_keys()
    {
        var result = StringUtil.ParseQueryStringUsingJson("?Param1=a+b&Param2=&param1=%2B", QueryTestContext.Default.QueryDto);
        result!.Param1.Should().Be("a b,+");
        result.Param2.Should().Be(0);
    }

    [Test]
    public void Query_parameters_decode_spaces_and_escaped_plus_signs()
    {
        var result = StringUtil.GetQueryParameters("https://example.com/?a+b=c+d&k=a+%2Bb&a+b=later");
        result!["a b"].Should().Be("c d");
        result["k"].Should().Be("a +b");
        StringUtil.GetQueryParameters("https://example.com/").Should().BeNull();
    }

    private readonly IStringUtil _util;

    public StringUtilTests(Host host) : base(host)
    {
        _util = Resolve<IStringUtil>(true);
    }

    [Test]
    public void Template_formats_numbers_and_guids_like_ToString()
    {
        Guid id = Guid.NewGuid();
        const decimal amount = -1234.567m;
        StringUtil.BuildStringFromTemplate("{id} {amount} {min} {max}", id, amount, long.MinValue, ulong.MaxValue)
                  .Should().Be($"{id} {amount} {long.MinValue} {ulong.MaxValue}");
    }

    [Test]
    public void Combined_id_reuses_single_nonempty_key()
    {
        string key = Guid.NewGuid().ToString();
        StringUtil.ToCombinedId(null, key, "").Should().BeSameAs(key);
        StringUtil.ToCombinedId("one", null, "", "two", "three").Should().Be("one:two:three");
    }

    [Test]
    public void Query_names_are_decoded_and_fragments_are_ignored()
    {
        StringUtil.GetQueryParameter("page#anchor?key=value", "key").Should().BeNull();
        StringUtil.GetQueryParameter("page?a+b=first&a%2Bb=second", "a+b").Should().Be("second");
        StringUtil.GetQueryParameter("page?a%20b=first", "a%20b").Should().BeNull();
    }

    [Test]
    public void Struct_query_binding_uses_public_setters_and_invariant_values()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
            Guid id = Guid.NewGuid();
            var model = _util.ParseQueryString<QueryValues>($"Amount=12.5&Count=&Day=monday&Id={id}&InternalValue=oops");
            model.Amount.Should().Be(12.5m);
            model.Count.Should().BeNull();
            model.Day.Should().Be(DayOfWeek.Monday);
            model.Id.Should().Be(id);
            model.InternalValue.Should().BeNull();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void ToCombinedId_with_null_should_return_expected()
    {
        string result = StringUtil.ToCombinedId();

        result.Should().Be("");
    }

    [Test]
    public void ToCombinedId_with_double_null_should_return_expected()
    {
        string result = StringUtil.ToCombinedId(null, null);

        result.Should().Be("");
    }

    [Test]
    public void ToCombinedId_with_value_and_null_should_return_expected()
    {
        string result = StringUtil.ToCombinedId("test", null);

        result.Should().Be("test");
    }

    [Test]
    public void ToCombinedId_with_values_should_return_expected()
    {
        string result = StringUtil.ToCombinedId("test", "two");

        result.Should().Be("test:two");
    }

    [Test]
    public void ToCombinedId_with_empty_should_return_expected()
    {
        string result = StringUtil.ToCombinedId("test", "");

        result.Should().Be("test");
    }

    [Test]
    public void ToCombinedId_with_whitespace_should_return_expected()
    {
        string result = StringUtil.ToCombinedId(" ", "test");

        result.Should().Be(" :test");
    }

    [Test]
    public void GetQueryParameter_should_get_value()
    {
        string? result = StringUtil.GetQueryParameter("https://example.com/page?param1=value1&param2=value2&param3=value3", "param1");

        result.Should().Be("value1");
    }

    [Test]
    public void GetQueryParameter_should_decode_form_components()
    {
        string? result = StringUtil.GetQueryParameter("https://example.com/page?return+url=%2Faccount+settings", "return url");

        result.Should().Be("/account settings");
    }

    [Test]
    public void GetQueryParameter_should_exclude_fragment()
    {
        string? result = StringUtil.GetQueryParameter("https://example.com/page?returnUrl=%2Faccount#section", "returnUrl");

        result.Should().Be("/account");
    }

    [Test]
    public void GetQueryParameter_with_no_parameter_should_return_null()
    {
        string? result = StringUtil.GetQueryParameter("https://example.com/page", "param1");

        result.Should().BeNull();
    }

    [Test]
    public void BuildStringFromTemplate_with_one_param()
    {
        string result = StringUtil.BuildStringFromTemplate("{test} blah", 3);

        result.Should().Be("3 blah");
    }

    [Test]
    public void BuildStringFromTemplate_with_two_params()
    {
        string result = StringUtil.BuildStringFromTemplate("{test} blah {test}", 3, 4);

        result.Should().Be("3 blah 4");
    }

    [Test]
    public void BuildStringFromTemplate_with_two_params_not_fully_braced()
    {
        string result = StringUtil.BuildStringFromTemplate("{test} blah {test", 3, 4);

        result.Should().Be("3 blah {test");
    }

    [Test]
    public void BuildStringFromTemplate_with_null_param()
    {
        string result = StringUtil.BuildStringFromTemplate("{test} blah {bar}", 3, null, 5);

        result.Should().Be("3 blah 5");
    }

    [Test]
    public void BuildStringFromTemplate_with_only_null_param()
    {
        string result = StringUtil.BuildStringFromTemplate("{test} blah {bar}", null);

        result.Should().Be("{test} blah {bar}");
    }

    [Test]
    public void BuildStringFromTemplate_with_no_param()
    {
        string result = StringUtil.BuildStringFromTemplate("{test} blah {bar}");

        result.Should().Be("{test} blah {bar}");
    }

    [Test]
    public void GetDomainFromEmail_should_get_domain()
    {
        const string test = "blah@blah.com";
        string? result = _util.GetDomainFromEmail(test);
        result.Should().Be("blah.com");
    }

    [Test]
    [Arguments("blahhttps://google.com", "https://google.com")]
    [Arguments("blah https://google.com", "https://google.com")]
    [Arguments("[url=https://google.com]", "https://google.com")]
    [Arguments("[url=http://google.com]", "http://google.com")]
    [Arguments("foowww.google.com]", "www.google.com")]
    [Arguments("google.com", null)]
    public void ExtractUrls_should_extract(string input, string? expected)
    {
        string? result = StringUtil.ExtractUrls(input)?.FirstOrDefault();
        result.Should().Be(expected);
    }

    [Test]
    public void ExtractUrls_should_extract_multiple()
    {
        List<string>? result = StringUtil.ExtractUrls("https://google.com https://www.foobar.com blue")!;
        result.Count.Should().Be(2);
    }

    [Test]
    public void ParseQueryString_ShouldParseStringToModel()
    {
        // Arrange
        var queryString = "Param1=value1&Param2=123&Param3=true";

        // Act
        var result = _util.ParseQueryString<QueryDto>(queryString);

        // Assert
        result.Param1.Should().Be("value1");
        result.Param2.Should().Be(123);
        result.Param3.Should().BeTrue();
    }

    [Test]
    public void ParseQueryString_ShouldHandleMissingParameters()
    {
        // Arrange
        const string queryString = "Param1=value1";

        // Act
        var result = _util.ParseQueryString<QueryDto>(queryString);

        // Assert
        result.Param1.Should().Be("value1");
        result.Param2.Should().Be(0); // default int value
        result.Param3.Should().BeFalse(); // default bool value
    }

    [Test]
    public void ParseQueryString_with_question_ShouldHandleMissingParameters()
    {
        // Arrange
        var queryString = "?Param1=value1";

        // Act
        var result = _util.ParseQueryString<QueryDto>(queryString);

        // Assert
        result.Param1.Should().Be("value1");
        result.Param2.Should().Be(0); // default int value
        result.Param3.Should().BeFalse(); // default bool value
    }

    [Test]
    public void ParseQueryString_ShouldHandleInvalidConversions()
    {
        // Arrange
        var queryString = "Param2=invalid";

        // Act
        Action act = () => _ = _util.ParseQueryString<QueryDto>(queryString);

        // Assert
        act.Should().Throw<FormatException>();
    }

    [Test]
    public void Query_lookup_matches_escaped_names_and_long_values()
    {
        string value = string.Concat(Enumerable.Repeat("a+%2B%C3%A9", 128));
        foreach (string key in new[] { "my+key", "my%20key", "%2B", "%u0041", "%C3%A9", "%GG", "%ff" })
        {
            string name = System.Web.HttpUtility.UrlDecode(key);
            string url = $"?{key}={value}&other=x";
            StringUtil.GetQueryParameter(url, name).Should().Be(System.Web.HttpUtility.UrlDecode(value));
            StringUtil.GetQueryParameter(url, name + "!").Should().BeNull();
        }
    }
}
