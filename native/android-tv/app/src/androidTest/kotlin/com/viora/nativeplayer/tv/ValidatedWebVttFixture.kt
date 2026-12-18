package com.viora.nativeplayer.tv

import android.net.Uri
import android.os.Looper
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.ByteArrayDataSource
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.FileDataSource
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.MergingMediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.extractor.ExtractorsFactory
import androidx.media3.extractor.text.SubtitleExtractor
import androidx.media3.extractor.text.SubtitleParser
import androidx.media3.extractor.text.webvtt.WebvttParser
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.nio.charset.CodingErrorAction
import java.nio.file.Files
import java.nio.file.LinkOption
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Test-only prototype for an explicit, in-process, validated caption producer.
 * Never route an ordinary item through eager Media3 based on its MIME or path alone.
 */
@androidx.annotation.OptIn(UnstableApi::class)
internal class ValidatedWebVttFixture private constructor(
    private val owner: MediaItem,
    private val snapshots: List<Snapshot>,
) {
    private data class Snapshot(val config: MediaItem.SubtitleConfiguration, val bytes: ByteArray)
    private val consumed = AtomicBoolean()

    /** Exact in-process item, no reconstituting a receipt from a URI, ID, or identical item copy. */
    fun take(item: MediaItem): MediaSource? {
        if (item !== owner || !consumed.compareAndSet(false, true)) return null
        val sources = arrayListOf<MediaSource>(ProgressiveMediaSource.Factory(FileDataSource.Factory()).createMediaSource(owner))
        for ((config, bytes) in snapshots) {
            val format = Format.Builder().setId(config.id).setLabel(config.label).setLanguage(config.language)
                .setSelectionFlags(config.selectionFlags).setRoleFlags(config.roleFlags).setSampleMimeType(MimeTypes.TEXT_VTT)
                .build()
            sources.add(ProgressiveMediaSource.Factory(
                DataSource.Factory { ByteArrayDataSource(bytes) },
                ExtractorsFactory { arrayOf(SubtitleExtractor(WebvttParser(), format)) },
            ).setLoadOnlySelectedTracks(false).createMediaSource(MediaItem.fromUri(config.uri)))
        }
        return MergingMediaSource(*sources.toTypedArray())
    }

    companion object {
        private const val MAX_BYTES = 64 * 1024
        private const val MAX_TRACKS = 4
        private const val MAX_CUES = 128
        private val timing = Regex("""([0-9]{2}):([0-5][0-9]):([0-5][0-9])\.([0-9]{3}) --> ([0-9]{2}):([0-5][0-9]):([0-5][0-9])\.([0-9]{3})""")

        @JvmStatic
        fun issue(directory: File, item: MediaItem): ValidatedWebVttFixture? {
            check(Looper.myLooper() != Looper.getMainLooper()) { "WebVTT validation requires a worker" }
            val local = item.localConfiguration ?: return null
            val configs = local.subtitleConfigurations
            if (configs.size !in 1..MAX_TRACKS ||
                local.mimeType != null && local.mimeType != MimeTypes.VIDEO_MP4 ||
                local.drmConfiguration != null || local.adsConfiguration != null || local.tag != null ||
                local.streamKeys.isNotEmpty() || local.customCacheKey != null || local.imageDurationMs != C.TIME_UNSET ||
                item.clippingConfiguration != MediaItem.ClippingConfiguration.UNSET ||
                item.liveConfiguration != MediaItem.LiveConfiguration.UNSET ||
                item.requestMetadata != MediaItem.RequestMetadata.EMPTY || item.requestMetadata.extras != null
            ) return null
            return try {
                val absolute = directory.absoluteFile
                val parent = directory.canonicalFile
                if (ownedChild(absolute, parent, local.uri, ".mp4") == null) return null
                val seen = HashSet<File>()
                val verified = configs.map { config ->
                    if (config.mimeType != MimeTypes.TEXT_VTT) return null
                    val file = ownedChild(absolute, parent, config.uri, ".vtt") ?: return null
                    if (!seen.add(file)) return null
                    val bytes = Files.newInputStream(file.toPath(), LinkOption.NOFOLLOW_LINKS).use {
                        it.readNBytes(MAX_BYTES + 1)
                    }
                    if (bytes.isEmpty() || bytes.size > MAX_BYTES || !validPlainVtt(bytes)) return null
                    Snapshot(config, bytes)
                }
                ValidatedWebVttFixture(item, verified)
            } catch (_: IOException) {
                null
            } catch (_: SecurityException) {
                null
            } catch (_: IllegalArgumentException) {
                // Pinned Media3 parser rejects malformed or unsupported input;
                // nothing can publish a source from this set.
                null
            }
        }

        private fun ownedChild(absolute: File, parent: File, uri: Uri, suffix: String): File? {
            if (uri.scheme != "file" || !uri.encodedAuthority.isNullOrEmpty() ||
                uri.encodedQuery != null || uri.encodedFragment != null) return null
            val file = File(uri.path ?: return null)
            val folder = file.parentFile ?: return null
            if (file.name.length !in 1..128 || !file.name.endsWith(suffix, true) ||
                Uri.fromFile(file) != uri || (folder != absolute && folder != parent) ||
                folder.canonicalFile != parent ||
                file.canonicalFile != File(parent, file.name) || !file.isFile) return null
            return file
        }

        // Narrow initial contract: plain header, nonoverlapping explicit time ranges,
        // plain text, no cue settings/styles/identifiers. The stock path owns all other
        // WebVTT. Reject skipped malformed blocks rather than only checking "some cue".
        private fun validPlainVtt(bytes: ByteArray): Boolean {
            val text = Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(bytes)).toString()
            val lines = text.replace("\r\n", "\n").split('\n')
            if (lines.size < 4 || lines[0] != "WEBVTT" || lines[1] != "") return false
            val expected = ArrayList<Pair<Long, Long>>()
            var line = 2
            var priorEnd = 0L
            while (line < lines.size) {
                if (lines[line].isEmpty()) {
                    line++
                    continue
                }
                val groups = timing.matchEntire(lines[line++])?.groupValues ?: return false
                fun us(n: Int) = (groups[n].toLong() * 3_600_000 + groups[n + 1].toLong() * 60_000 +
                    groups[n + 2].toLong() * 1_000 + groups[n + 3].toLong()) * 1_000
                val start = us(1)
                val end = us(5)
                if (expected.size == MAX_CUES || start < priorEnd || end <= start) return false
                val first = line
                while (line < lines.size && lines[line].isNotEmpty()) {
                    val cue = lines[line++]
                    if (cue.isBlank() || cue.length > 512 || cue.any { it.isISOControl() || it == '<' || it == '>' || it == '&' }) {
                        return false
                    }
                }
                if (line == first) return false
                expected.add(start to end - start)
                priorEnd = end
            }
            if (expected.isEmpty()) return false
            val actual = ArrayList<Pair<Long, Long>>()
            WebvttParser().parse(bytes, 0, bytes.size, SubtitleParser.OutputOptions.allCues()) {
                if (it.cues.isNotEmpty()) {
                    require(actual.size < MAX_CUES)
                    actual.add(it.startTimeUs to it.durationUs)
                }
            }
            return expected == actual
        }
    }
}
