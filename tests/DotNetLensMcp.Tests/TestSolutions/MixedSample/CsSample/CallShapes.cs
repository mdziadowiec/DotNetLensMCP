namespace CsSample;

// Call shapes for get_call_graph: a diamond (Top calls Left and Right, which both call Bottom)
// and two methods that call each other.
public class CallShapes
{
    public void Top()
    {
        Left();
        Right();
    }

    private void Left() => Bottom();

    private void Right() => Bottom();
    /// <summary>Ends both branches of the diamond that <see cref="Top"/> starts.</summary>
    private void Bottom()
    {
    }

    public void Ping(int n)
    {
        if (n > 0) Pong(n - 1);
    }

    public void Pong(int n)
    {
        if (n > 0) Ping(n - 1);
    }
}
