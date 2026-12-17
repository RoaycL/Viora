package com.viora.nativeplayer.tv

import java.nio.ByteBuffer

/** Deliberately understands only the bounded dry-run planner output, not raw Flutter config. */
internal object SeekStepPlan {
    const val MAX_BYTES = 4_096

    fun decode(bytes: ByteArray): Int? {
        if (bytes.isEmpty() || bytes.size > MAX_BYTES) return null
        return try {
            Cursor(Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString()).read()
        } catch (_: IllegalArgumentException) {
            null
        } catch (_: java.nio.charset.CharacterCodingException) {
            null
        }
    }

    private class Cursor(private val input: String) {
        private var offset = 0

        fun read(): Int {
            var windows: Int? = null
            var tv: Int? = null
            var windowsSubtitle: Int? = null
            var tvSubtitle: Int? = null
            val fields = record { key ->
                when (key) {
                    "dryRun" -> {
                        whitespace()
                        require(input.startsWith("true", offset))
                        offset += 4
                    }
                    "windows" -> record {
                        when (it) {
                            "seek-step-v1" -> windows = number().also { n -> require(n in steps) }
                            "subtitle-v1" -> windowsSubtitle = number().also { n -> require(n in 0..4) }
                            else -> throw Invalid()
                        }
                    }
                    "android-tv" -> record {
                        when (it) {
                            "native_seek_step_v1" -> tv = number().also { n -> require(n in steps) }
                            "native_subtitle_v1" -> tvSubtitle = number().also { n -> require(n in 0..4) }
                            "native_buffer_mib_v1" -> require(number() in buffers)
                            else -> throw Invalid()
                        }
                    }
                    "skipped" -> require(record {
                        require(it == "otherConfigFields" || it == "otherPlaybackFields")
                        number()
                    }.size == 2)
                    else -> throw Invalid()
                }
            }
            whitespace()
            require(fields.size == 4 && offset == input.length && windows != null &&
                windows == tv && windowsSubtitle == tvSubtitle)
            return requireNotNull(tv)
        }

        private fun record(consume: (String) -> Unit): Set<String> {
            expect('{')
            val seen = mutableSetOf<String>()
            if (take('}')) return seen
            do {
                val key = key()
                require(seen.add(key))
                expect(':')
                consume(key)
            } while (take(','))
            expect('}')
            return seen
        }

        private fun key(): String {
            expect('"')
            val key = StringBuilder()
            while (offset < input.length && key.length < 32) {
                val ch = input[offset++]
                if (ch == '"') return key.toString()
                if (ch == '\\') {
                    // Only ASCII known keys are admitted. Accept their JSON
                    // Unicode spelling so literal/escaped duplicates collide.
                    require(input.getOrNull(offset++) == 'u' && offset + 4 <= input.length)
                    var code = 0
                    repeat(4) {
                        val h = input[offset++]
                        require(h in '0'..'9' || h in 'a'..'f' || h in 'A'..'F')
                        code = code * 16 + h.digitToInt(16)
                    }
                    require(code in 0x20..0x7e)
                    key.append(code.toChar())
                } else {
                    require(ch.code in 0x20..0x7e)
                    key.append(ch)
                }
            }
            throw Invalid()
        }

        private fun number(): Int {
            whitespace()
            val start = offset
            while (offset < input.length && input[offset] in '0'..'9') {
                require(++offset - start <= 10)
            }
            require(start < offset && (offset - start == 1 || input[start] != '0'))
            return input.substring(start, offset).toInt()
        }

        private fun whitespace() {
            while (offset < input.length && input[offset] in " \t\r\n") offset++
        }

        private fun take(ch: Char): Boolean {
            whitespace()
            if (input.getOrNull(offset) != ch) return false
            offset++
            return true
        }

        private fun expect(ch: Char) { require(take(ch)) }
    }

    private class Invalid : IllegalArgumentException()
    private val steps = setOf(5, 10, 15, 30)
    private val buffers = setOf(64, 256, 512, 1024, 2048)
}
