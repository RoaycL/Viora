# TV subtitle duration control (experiment only)

This branch is an isolated, synthetic comparison. Do not merge it as a fix. The Windows/TV native pull request and stable release are unchanged.

Both playback arms use the same owned ten-second MP4 and nine-second WebVTT, the same eager Media3 sources and actual K/C/K input, and make no explicit seek. Only propagation of the selected subtitle's duration map differs: one arm freezes its initial unknown duration, the other forwards the actual nine-second duration. The outcome is either a current cue, no cue during a sampled eligible window, or inconclusive. A successful forwarded arm does not by itself explain the stock lazy-path failure.

The branch-specific workflow runs only these controls in fresh GitHub-hosted Android TV and Google TV environments. It does not sign, publish, access an account, or replace the original shortcut gate.
