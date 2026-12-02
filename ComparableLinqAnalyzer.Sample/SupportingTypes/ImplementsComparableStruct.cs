using System;

namespace ComparableLinqAnalyzer.Sample;

public record struct ImplementsComparableStruct : IComparable
{
    public int Value { get; set; }

    public int CompareTo(object? obj)
    {
        return Value.CompareTo(((ImplementsComparableStruct)obj!).Value);
    }
}
