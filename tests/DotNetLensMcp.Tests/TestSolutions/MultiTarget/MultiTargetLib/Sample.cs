namespace MultiTargetLib;

// Compiled once per target framework, so its diagnostics are reported once per target.
public class Sample
{
    public void Shared()
    {
        // CS0168 in every target.
        int unusedEverywhere;
    }

#if NET8_0
    public void Net8Only()
    {
        // CS0168 only in the net8.0 target.
        int unusedOnNet8;
    }
#endif
}
