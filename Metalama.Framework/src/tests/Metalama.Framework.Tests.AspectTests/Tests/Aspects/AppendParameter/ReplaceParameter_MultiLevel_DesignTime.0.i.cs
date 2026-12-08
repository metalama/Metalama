using Metalama.Framework.RunTime;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.AppendParameter.ReplaceParameter_MultiLevel_DesignTime
{
  partial class Base
  {
    public Base(int x, [AspectGenerated] ICovariant<Base> service = null) : this(x)
    {
    }
  }
}