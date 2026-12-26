#!/usr/bin/env dotnet
#:include DebugPlayerSmoke.cs
#:property PublishAot=false
using System.Diagnostics;

if (args is not ["--window", var app])
    throw new ArgumentException("Pass --window <absolute Windows Debug exe>.");
if (!OperatingSystem.IsWindows() || !Environment.UserInteractive ||
    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") != "RoaycL/Viora" ||
    Process.GetCurrentProcess().SessionId == 0)
    throw new InvalidOperationException("This native input proof requires the disposable interactive Windows GitHub-hosted runner.");
await DebugPlayerSmoke.Run(app, "RunPlaybackRateSmoke", "VIORA_DEBUG_RATE_SMOKE",
    "viora_winui_debug_local_rate_routed=passed");
