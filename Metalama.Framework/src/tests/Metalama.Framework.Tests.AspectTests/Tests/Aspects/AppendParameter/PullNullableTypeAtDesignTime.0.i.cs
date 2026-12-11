using System;
using Metalama.Framework.RunTime;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.AppendParameter.PullNullableTypeAtDesignTime
{
  partial class TargetClass
  {
    public TargetClass([AspectGenerated] IFormatProvider? formatProvider = null) : this()
    {
    }
    public TargetClass(int x, [AspectGenerated] IFormatProvider? formatProvider = null) : this(x)
    {
    }
  }
}