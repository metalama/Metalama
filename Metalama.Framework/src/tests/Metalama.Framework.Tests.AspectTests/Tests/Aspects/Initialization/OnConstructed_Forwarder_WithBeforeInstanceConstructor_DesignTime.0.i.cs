using Metalama.Framework.RunTime;
using Metalama.Framework.RunTime.Initialization;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Initialization.OnConstructed_Forwarder_WithBeforeInstanceConstructor_DesignTime
{
  partial class Document : IInitializable
  {
    protected virtual void OnConstructed(InitializationContext context = default)
    {
    }
    public Document() : this(context: default)
    {
    }
    public virtual void Initialize(InitializationContext context = default)
    {
    }
    public Document([AspectGenerated] InitializationContext context)
    {
    }
  }
}