package com.viora.nativeplayer.tv

import android.net.Uri
import androidx.media3.common.C
import androidx.media3.common.Format
import androidx.media3.common.MediaItem
import androidx.media3.common.MimeTypes
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.ByteArrayDataSource
import androidx.media3.datasource.DataSource
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.source.ProgressiveMediaSource
import androidx.media3.extractor.ExtractorsFactory
import androidx.media3.extractor.text.SubtitleExtractor
import androidx.media3.extractor.text.SubtitleParser
import androidx.media3.extractor.text.webvtt.WebvttParser
import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.nio.charset.CodingErrorAction

/** One validated test-owned caption, never a received URI. */
@androidx.annotation.OptIn(UnstableApi::class)
internal class FixtureCatalogCaption private constructor(
    private val owner: HttpsProvider.PlaybackReceipt,
    private val snapshot: ByteArray,
) {
    fun matches(receipt: HttpsProvider.PlaybackReceipt) = owner === receipt

    val configuration = MediaItem.SubtitleConfiguration.Builder(Uri.parse("viora-fixture:///catalog.vtt"))
        .setId("fixture-catalog-en").setMimeType(MimeTypes.TEXT_VTT).setLanguage("en")
        .setLabel("试验外挂字幕").setSelectionFlags(C.SELECTION_FLAG_DEFAULT).build()

    fun mediaSource(): MediaSource {
        val raw = Format.Builder().setId(configuration.id).setSampleMimeType(configuration.mimeType)
            .setLanguage(configuration.language).setLabel(configuration.label)
            .setSelectionFlags(configuration.selectionFlags).build()
        return ProgressiveMediaSource.Factory(
            DataSource.Factory { ByteArrayDataSource(snapshot) },
            ExtractorsFactory { arrayOf(SubtitleExtractor(WebvttParser(), raw)) },
        ).setLoadOnlySelectedTracks(false).createMediaSource(MediaItem.fromUri(configuration.uri))
    }

    companion object {
        const val PATH = "/fixture/emby/Videos/film-tv/clip-tv/Subtitles/2/Stream.vtt"
        const val MAX_BYTES = 4_096
        private const val PREFIX = "WEBVTT\n\n00:00:00.000 --> 00:00:07.000\n"

        fun validate(owner: HttpsProvider.PlaybackReceipt, body: ByteArray): FixtureCatalogCaption? {
            if (body.size !in 1..MAX_BYTES) return null
            val plain = try {
                Charsets.UTF_8.newDecoder().onMalformedInput(CodingErrorAction.REPORT)
                    .onUnmappableCharacter(CodingErrorAction.REPORT).decode(ByteBuffer.wrap(body)).toString()
            } catch (_: CharacterCodingException) {
                return null
            }
            if (plain.length < PREFIX.length + 3 || !plain.startsWith(PREFIX) || !plain.endsWith("\n\n")) return null
            val text = plain.substring(PREFIX.length, plain.length - 2)
            if (text.length !in 1..96 || text.isBlank() || text.any { it.isISOControl() || it in "<>&" }) return null
            var cues = 0
            try {
                WebvttParser().parse(body, 0, body.size, SubtitleParser.OutputOptions.allCues()) { entry ->
                    require(++cues == 1 && entry.startTimeUs == 0L && entry.durationUs == 7_000_000L &&
                        entry.cues.singleOrNull()?.text?.toString() == text)
                }
            } catch (_: IllegalArgumentException) {
                return null
            }
            return if (cues == 1) FixtureCatalogCaption(owner, body.copyOf()) else null
        }
    }
}
