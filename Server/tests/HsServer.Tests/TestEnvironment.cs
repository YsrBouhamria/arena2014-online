using System.Runtime.CompilerServices;
using HsServer.Protocol;

namespace HsServer.Tests;

internal static class TestEnvironment
{
    public static readonly string ProjectRoot = FindProjectRoot();

    [ModuleInitializer]
    internal static void Init() => GameAssemblies.Initialize();

    /// <summary>Every recorded session: live recorder folder plus backups under RESEARCH/captures.</summary>
    public static IReadOnlyList<string> Sessions => Recording.FindSessions(
        Path.Combine(ProjectRoot, "Hearthstone main game", "BepInEx", "HsRecorder"),
        Path.Combine(ProjectRoot, "RESEARCH", "captures"));

    private static string FindProjectRoot()
    {
        // local addition: the same lookup as the server (GameFolder), so the tests also run from a repo cloned into a game folder
        string root = GameFolder.ProjectRoot();
        return Directory.Exists(Path.Combine(root, "Server", "src")) ? root : throw new DirectoryNotFoundException("project root not found");
    }
}
