using System;

namespace Soenneker.Utils.String.Tests.Dtos;

public struct QueryValues
{
    public decimal? Amount { get; set; }
    public int? Count { get; set; }
    public DayOfWeek Day { get; set; }
    public Guid Id { get; set; }
    public string? InternalValue { get; private set; }
}
