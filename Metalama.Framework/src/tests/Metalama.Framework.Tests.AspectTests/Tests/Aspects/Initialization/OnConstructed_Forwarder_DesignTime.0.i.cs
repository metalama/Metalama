using Metalama.Framework.RunTime;
using Metalama.Framework.RunTime.Initialization;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Initialization.OnConstructed_Forwarder_DesignTime
{
  partial class ExplicitConstructors
  {
    protected virtual void OnConstructed(InitializationContext context = default)
    {
    }
    public ExplicitConstructors([AspectGenerated] InitializationContext context) : this()
    {
    }
    public ExplicitConstructors(int value, [AspectGenerated] InitializationContext context = default) : this(value)
    {
    }
  }
}