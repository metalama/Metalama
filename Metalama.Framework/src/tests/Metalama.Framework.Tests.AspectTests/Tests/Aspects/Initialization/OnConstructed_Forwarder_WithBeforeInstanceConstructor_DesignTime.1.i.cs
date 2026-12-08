using Metalama.Framework.RunTime;
using Metalama.Framework.RunTime.Initialization;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Initialization.OnConstructed_Forwarder_WithBeforeInstanceConstructor_DesignTime
{
  partial class Report : IInitializable
  {
    protected virtual void OnConstructed(InitializationContext context = default)
    {
    }
    public virtual void Initialize(InitializationContext context = default)
    {
    }
    public Report([AspectGenerated] InitializationContext context) : this()
    {
    }
    public Report(string title, [AspectGenerated] InitializationContext context = default) : this(title)
    {
    }
  }
}