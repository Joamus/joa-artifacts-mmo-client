using System.Runtime.CompilerServices;
using Application;
using JoaArtifactsMMOClient.Infrastructure;

namespace JoaArtifactsMMOClientTests.Helpers;

internal static class TestLoggingSetup
{
    [ModuleInitializer]
    public static void Initialize()
    {
        AppLogger.DisableLogging = true;
    }
}
