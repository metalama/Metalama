using System;
using Metalama.Framework.RunTime;
namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.AppendParameter.Preserved_DesignTime
{
  partial class A
  {
    public A(int id, [AspectGenerated] DateTime creationTime) : this(id)
    {
    }
  }
}