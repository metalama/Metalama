// Copyright (c) 2020-2025 SharpCrafters s.r.o. and contributors.
// SharpCrafters s.r.o. licenses this file to you under either the MIT license or a proprietary license, depending on the repository from which it was obtained.
// Refer to LICENSE.md in the repository root for complete details.

// On .NET 10, runtime-async is a preview feature and AsyncHelpers is marked as experimental.
#pragma warning disable SYSLIB5007

using System.Threading.Tasks;

namespace Metalama.Framework.Tests.AspectTests.Tests.Aspects.Async.IsAsync_CrossAssembly_RuntimeAsync
{
    public class BaseClass
    {
        public async Task<int> AsyncMethod()
        {
            await Task.Yield();

            return 0;
        }

        public Task<int> NonAsyncMethod() => Task.FromResult( 0 );
    }
}
