using Metalama.Framework.RunTime;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.AppendParameter.ReplaceParameter_MultiLevel_DesignTime
{
  partial class Derived
  {
    public Derived(int x, [AspectGenerated] ICovariant<Derived> service = null) : this(x)
    {
    }
  }
}