#!/usr/bin/env dotnet
#:include DebugPlayerSmoke.cs
#:property PublishAot=false

if (args is not ["--window", var app])
    throw new ArgumentException("Pass --window <absolute Windows Debug exe>.");
await DebugPlayerSmoke.Run(app, "RunAudioSmoke", "VIORA_DEBUG_AUDIO_SMOKE",
    "VIORA_WINUI_AUDIO: native audio track changed and fresh source restored default.");
