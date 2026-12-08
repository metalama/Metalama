using Metalama.Framework.RunTime;
using Metalama.Framework.RunTime.Initialization;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Initialization.OnConstructed_Forwarder_WithBeforeInstanceConstructor_DesignTime
{
  partial class WeightedReport
  {
    public WeightedReport() : this(context: default)
    {
    }
    public WeightedReport([AspectGenerated] InitializationContext context)
    {
    }
  }
}