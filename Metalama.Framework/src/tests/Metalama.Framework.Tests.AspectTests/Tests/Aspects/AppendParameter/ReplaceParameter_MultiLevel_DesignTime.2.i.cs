using Metalama.Framework.RunTime;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.AppendParameter.ReplaceParameter_MultiLevel_DesignTime
{
  partial class Middle
  {
    public Middle(int x, [AspectGenerated] ICovariant<Middle> service = null) : this(x)
    {
    }
  }
}