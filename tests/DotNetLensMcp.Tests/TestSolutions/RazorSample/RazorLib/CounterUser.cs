namespace RazorLib;

public class CounterUser
{
    public int Read(Counter counter) => counter.Count + counter.Start;
}
