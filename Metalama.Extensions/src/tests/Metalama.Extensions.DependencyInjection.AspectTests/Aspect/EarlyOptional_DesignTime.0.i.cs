using Metalama.Framework.RunTime;
namespace Metalama.Extensions.DependencyInjection.AspectTests.Aspect.EarlyOptional_DesignTime
{
  partial class TargetClass
  {
    public TargetClass([AspectGenerated] IFormatProvider? formatProvider = null) : this()
    {
    }
  }
}