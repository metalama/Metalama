using Metalama.Framework.RunTime;
namespace Metalama.Extensions.DependencyInjection.AspectTests.Aspect.LazyRequired_DesignTime
{
  partial class TargetClass
  {
    private Func<IFormatProvider> _formatProviderFunc;
    private IFormatProvider? _formatProviderCache;
    public TargetClass([AspectGenerated] Func<IFormatProvider>? formatProvider = null) : this()
    {
    }
    public TargetClass(int x, IFormatProvider existingParameter, [AspectGenerated] Func<IFormatProvider>? formatProvider = null) : this(x, existingParameter)
    {
    }
  }
}