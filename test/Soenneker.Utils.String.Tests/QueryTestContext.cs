using System.Text.Json.Serialization;
using Soenneker.Utils.String.Tests.Dtos;

namespace Soenneker.Utils.String.Tests;

[JsonSerializable(typeof(QueryDto))]
internal partial class QueryTestContext : JsonSerializerContext
{
}
