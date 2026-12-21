namespace Soenneker.Utils.String;

internal struct QueryPart(int start, int equalsIndex, int end, bool isDuplicate)
{
    internal readonly int Start = start;
    internal readonly int EqualsIndex = equalsIndex;
    internal readonly int End = end;
    internal readonly bool IsDuplicate = isDuplicate;
    internal int Next = -1;
}
