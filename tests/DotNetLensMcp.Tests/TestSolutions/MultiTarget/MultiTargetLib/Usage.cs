namespace MultiTargetLib;

// Uses Sample, so references, callers and derived types exist in each target.
public class Derived : Sample
{
}

public static class Usage
{
    public static void Run() => new Derived().Shared();

    // An async void method, which find_async_violations reports.
    public static async void Fire() => await System.Threading.Tasks.Task.Yield();
}
