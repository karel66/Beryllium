using System.Runtime.CompilerServices;

using Beryllium.Handlers;

namespace Beryllium.Tests
{
    public sealed class UnloadingAssemblyTests
    {
        private static int _filesReleased;

        /// <summary>The files of an assembly that is gone are released, also when the wait ends because of another one.</summary>
        [Fact]
        public async Task An_assembly_that_is_gone_is_released_although_another_one_stays()
        {
            object stays = new();
            UnloadingAssembly gone = new("gone.dll", Unreferenced());

            await UnloadingAssembly.WaitAsync([gone, new UnloadingAssembly("stays.dll", new WeakReference(stays))], TimeSpan.Zero);

            Assert.False(gone.IsLoaded);
            Assert.Equal(1, Volatile.Read(ref _filesReleased));
            GC.KeepAlive(stays);
        }

        [MethodImpl(MethodImplOptions.NoInlining)] // or this test's stack frame could keep it alive
        private static WeakReference Unreferenced() => new(new Context(), trackResurrection: true);

        /// <summary>Like a load context, it leaves work to finalizers that can run only after a further collection, here two.</summary>
        private sealed class Context
        {
            ~Context() => _ = new Part();
        }

        private sealed class Part
        {
            ~Part() => _ = new File();
        }

        private sealed class File
        {
            ~File() => _ = Interlocked.Increment(ref _filesReleased);
        }
    }
}