package com.viora.nativeplayer.tv;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Intent;
import android.database.Cursor;
import android.net.Uri;
import android.os.Binder;
import android.os.Bundle;
import android.os.ParcelFileDescriptor;
import java.io.File;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;

/** Test APK only. The exported reader returns exactly one known synthetic regular document. */
public final class SeekPlanTestProvider extends ContentProvider {
    static final Uri DOCUMENT = Uri.parse("content://com.viora.nativeplayer.tv.test.seekfixture/plan.json");
    private static final byte[] PLAN = ("""
            {"dryRun":true,"windows":{"seek-step-v1":15,"subtitle-v1":4},"android-tv":{
              "native_seek_step_v1":15,"native_subtitle_v1":4,"native_buffer_mib_v1":512},
              "skipped":{"otherConfigFields":1,"otherPlaybackFields":0}}
            """).getBytes(StandardCharsets.UTF_8);

    @Override public boolean onCreate() { return true; }

    @Override public String getType(Uri uri) { return DOCUMENT.equals(uri) ? "application/json" : null; }

    @Override public Bundle call(String method, String unused, Bundle extras) {
        // uiAutomation's shell command stands in for the chooser process:
        // ActivityMonitor alone doesn't mint a framework URI grant.
        if (Binder.getCallingUid() != 2000 || !(method.equals("grant-fixture") || method.equals("revoke-fixture")))
            throw new SecurityException("Synthetic fixture control is shell-only");
        int read = Intent.FLAG_GRANT_READ_URI_PERMISSION;
        long identity = Binder.clearCallingIdentity();
        try {
            if (method.equals("grant-fixture"))
                getContext().grantUriPermission("com.viora.nativeplayer.tv", DOCUMENT, read);
            else
                getContext().revokeUriPermission(DOCUMENT, read);
        } finally {
            Binder.restoreCallingIdentity(identity);
        }
        Bundle result = new Bundle();
        result.putBoolean("seek_fixture_permission", true);
        return result;
    }

    @Override public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (!DOCUMENT.equals(uri) || !mode.equals("r")) throw new FileNotFoundException();
        File fixture = null;
        try {
            fixture = File.createTempFile("seek-plan-fixture-", ".json", getContext().getCacheDir());
            try (var output = new FileOutputStream(fixture)) { output.write(PLAN); }
            return ParcelFileDescriptor.open(fixture, ParcelFileDescriptor.MODE_READ_ONLY);
        } catch (IOException e) {
            throw new FileNotFoundException("Synthetic seek fixture unavailable");
        } finally {
            // Unlink immediately; the returned regular descriptor owns its bytes.
            if (fixture != null) fixture.delete();
        }
    }

    @Override public Cursor query(Uri uri, String[] columns, String select, String[] args, String order) { return null; }
    @Override public Uri insert(Uri uri, ContentValues values) { throw new UnsupportedOperationException(); }
    @Override public int update(Uri uri, ContentValues values, String select, String[] args) {
        throw new UnsupportedOperationException();
    }
    @Override public int delete(Uri uri, String select, String[] args) { throw new UnsupportedOperationException(); }
}
