using System.Text.Json;
using CompareShopAPI.Application.Admin;
using Xunit;

namespace CompareShopAPI.Tests;

public sealed class OptionalNullableIntTests
{
    [Fact]
    public void Missing_property_remains_unspecified()
    {
        var result = JsonSerializer.Deserialize<OptionalIntRequest>("{}");

        Assert.NotNull(result);
        Assert.False(result.Value.IsSpecified);
        Assert.Null(result.Value.Value);
    }

    [Fact]
    public void Null_property_is_specified_with_no_value()
    {
        var result = JsonSerializer.Deserialize<OptionalIntRequest>("{\"Value\":null}");

        Assert.NotNull(result);
        Assert.True(result.Value.IsSpecified);
        Assert.Null(result.Value.Value);
    }

    [Fact]
    public void Integer_property_is_specified_with_its_value()
    {
        var result = JsonSerializer.Deserialize<OptionalIntRequest>("{\"Value\":37}");

        Assert.NotNull(result);
        Assert.True(result.Value.IsSpecified);
        Assert.Equal(37, result.Value.Value);
    }

    [Theory]
    [InlineData("\"37\"")]
    [InlineData("37.5")]
    [InlineData("2147483648")]
    public void Non_integer_property_throws_json_exception(string jsonValue)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OptionalIntRequest>("{\"Value\":" + jsonValue + "}"));
    }

    [Theory]
    [InlineData(37, "37")]
    [InlineData(null, "null")]
    public void Specified_value_serializes_and_deserializes(int? value, string expectedJson)
    {
        var optional = new OptionalNullableInt(true, value);

        var json = JsonSerializer.Serialize(optional);
        var roundTripped = JsonSerializer.Deserialize<OptionalNullableInt>(json);

        Assert.Equal(expectedJson, json);
        Assert.True(roundTripped.IsSpecified);
        Assert.Equal(optional.Value, roundTripped.Value);
    }

    private sealed class OptionalIntRequest
    {
        public OptionalNullableInt Value { get; init; }
    }
}
