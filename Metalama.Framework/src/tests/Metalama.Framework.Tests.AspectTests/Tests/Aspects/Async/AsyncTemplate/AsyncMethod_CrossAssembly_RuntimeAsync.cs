// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

#if TEST_OPTIONS
// @DependencyLanguageFeature(runtime-async=on)
// @RequiredConstant(ROSLYN_5_12_0_OR_GREATER)
// @RequiredConstant(NET5_0_OR_GREATER)
#endif

// Reproduces #2438: the aspect is defined in an assembly compiled with runtime-async, so its async template
// has no AsyncStateMachineAttribute.

using System.Threading.Tasks;

namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Async.AsyncTemplate.AsyncMethod_CrossAssembly_RuntimeAsync
{
    // <target>
    internal class TargetCode
    {
        [Aspect]
        private int NormalMethod(int a)
        {
            return a;
        }
        
        [Aspect]
        private async Task<int> AsyncTaskResultMethod(int a)
        {
            await Task.Yield();
            return a;
        }

        [Aspect]
        private async Task AsyncTaskMethod()
        {
            await Task.Yield();
        }
    }
}