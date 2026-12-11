using Metalama.Framework.RunTime;
using Metalama.Framework.RunTime.Initialization;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Initialization.OnConstructed_Forwarder_DesignTime
{
  partial class ImplicitConstructor
  {
    protected virtual void OnConstructed(InitializationContext context = default)
    {
    }
    public ImplicitConstructor() : this(context: default)
    {
    }
    public ImplicitConstructor([AspectGenerated] InitializationContext context)
    {
    }
  }
}