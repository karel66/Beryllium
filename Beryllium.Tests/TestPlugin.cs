using System.Reflection;

namespace Beryllium.Tests
{
    /// <summary>The handler of the test assembly (Beryllium.Tests.Plugin), loaded from the folder that project is built to.</summary>
    internal static class TestPlugin
    {
        public const string Class = "Beryllium.Tests.Plugin.EchoHandler";

        /// <summary>The full path of the assembly, which the build notes in this one (see Beryllium.Tests.csproj).</summary>
        public static readonly string Assembly = typeof(TestPlugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(static a => a.Key == "TestPluginPath").Value!;

        /// <summary>The folder of the assembly.</summary>
        public static readonly string Folder = Path.GetDirectoryName(Assembly)!;
    }
}