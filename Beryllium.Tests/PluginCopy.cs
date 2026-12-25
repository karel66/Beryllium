using System.Runtime.CompilerServices;

namespace Beryllium.Tests
{
    /// <summary>
    /// A copy of the test handler assembly in a folder of its own, which a test can unload, delete and replace. The other
    /// tests load the original, so its file stays locked.
    /// </summary>
    internal sealed class PluginCopy : IDisposable
    {
        public PluginCopy()
        {
            _ = Directory.CreateDirectory(this.Folder);
            foreach (string file in Directory.GetFiles(TestPlugin.Folder))
            {
                File.Copy(file, Path.Combine(this.Folder, Path.GetFileName(file)));
            }
        }

        public string Folder { get; } = Path.Combine(Path.GetTempPath(), "beryllium-plugin-" + Guid.NewGuid().ToString("N"));

        public string Assembly => Path.Combine(this.Folder, Path.GetFileName(TestPlugin.Assembly));

        /// <summary>Deletes the assembly file, which throws while it is loaded, and puts it back.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Replace()
        {
            File.Delete(this.Assembly);
            File.Copy(TestPlugin.Assembly, this.Assembly);
        }

        public void Dispose()
        {
            Delete(this.Folder);
        }

        /// <summary>
        /// Deletes a folder with handler assemblies that nothing uses any more. .NET unloads them, and so unlocks the files,
        /// only when it collects their load contexts, so this makes it do that. What is still locked after 5 s is left behind.
        /// </summary>
        public static void Delete(string folder)
        {
            for (DateTime deadline = DateTime.UtcNow.AddSeconds(5); ;)
            {
                try
                {
                    Directory.Delete(folder, recursive: true);
                    return;
                }
                catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    Thread.Sleep(20);
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }
            }
        }
    }
}