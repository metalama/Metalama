// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

#if TEST_OPTIONS
// @DependencyLanguageFeature(runtime-async=on)
// @RequiredConstant(ROSLYN_5_12_0_OR_GREATER)
// @RequiredConstant(NET5_0_OR_GREATER)
#endif

// Tests that IMethod.IsAsync is true for an async method of an assembly compiled with runtime-async (#2438).

using System.Linq;
using Metalama.Framework.Aspects;
using Metalama.Framework.Code;

namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Async.IsAsync_CrossAssembly_RuntimeAsync
{
    public class Aspect : TypeAspect
    {
        [Introduce]
        public string Summary = string.Join(
            ", ",
            meta.Target.Type.BaseType!.Methods.OrderBy( m => m.Name ).Select( m => $"{m.Name}: IsAsync={m.IsAsync}" ) );
    }

    // <target>
    [Aspect]
    internal class TargetCode : BaseClass { }
}
