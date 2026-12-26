using System;

namespace Viora.WinUI;

// Result of closing a library browser, tied to the specific sign-in that opened
// it (not just the server/account ID: signing in to the same source again is new).
internal sealed class DraftLibraryExit(NativeSavedAccount.Handle original, bool rejected)
{
    internal Guid DraftId => original.DraftId;
    internal string Feedback => rejected ? "服务器已拒绝本次会话，请重新登录。"
        : "本页登录已结束。请重新打开服务器，核对线路后登录。";
    internal bool OwnsPresentation(NativeSavedAccount.Handle? visible) => ReferenceEquals(visible,original);

    // This may read the saved local line. Run off the UI thread; after awaiting
    // it the caller must check the mounted page and exact presentation owner.
    internal static DraftLibraryExit? Inspect(NativeSavedAccount accounts, NativeSavedAccount.Handle active,
        ProviderDraft draft, DraftLine line, NativeSavedAccount.Reason? reason = null) =>
        accounts.IsCurrent(active,draft,line) ? null : new(active,reason == NativeSavedAccount.Reason.Rejected);
}
