using VbNetSample.VbNetSample;

namespace CsSample;

// Uses the VB.NET project, so cross-language navigation has a C# starting point.
public class VbConsumer
{
    public int UseVb()
    {
        var service = new TestService(42);
        service.DoWork();
        return service.GetValue();
    }
}
