using Metalama.Framework.RunTime;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.AppendParameter.ReplaceParameter_Covariant_DesignTime
{
  partial class Derived
  {
    public Derived(int x, string name, [AspectGenerated] ICovariant<Derived> service = null) : this(x, name)
    {
    }
  }
}