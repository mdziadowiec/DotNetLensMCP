namespace CsSample;

// Overloads and an override, for the tools that take a method name.
public class TextJoiner
{
    public virtual string Join(string first, string second) => first + second;

    public string Join(string first, string second, string third) => Join(Join(first, second), third);
}

public class CommaJoiner : TextJoiner
{
    public override string Join(string first, string second) => first + ", " + second;
}
