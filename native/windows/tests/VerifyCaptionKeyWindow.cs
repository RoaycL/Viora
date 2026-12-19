#!/usr/bin/env dotnet
#:include DebugPlayerSmoke.cs
#:property PublishAot=false
if (args is not ["--window", var app]) throw new ArgumentException("Pass --window <absolute Windows Debug exe>.");
await DebugPlayerSmoke.Run(app, "RunCaptionKeySmoke", "VIORA_DEBUG_CAPTION_KEY_SMOKE",
    "viora_winui_debug_local_captions_routed=passed");
