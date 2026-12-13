package com.viora.nativeplayer.tv

/** Console adapter for the production TV policy, without Android or mock player APIs. */
fun main() {
    val opens = mutableMapOf<Int, ResumeSession>()
    for (line in System.`in`.bufferedReader().lineSequence()) {
        val fields = line.split(' ')
        val op = fields.first()
        if (op == "target" || op == "resume") {
            val (a, b, c) = fields.drop(1).map(String::toLong)
            val result = if (op == "target") seekTarget(a, b, c) else resumePosition(a, b, c == 1L)
            println("$op $result")
            continue
        }
        val id = fields[1].toInt()
        val ms = fields.getOrNull(2)?.toLong() ?: 0L
        if (op == "open") {
            opens[id] = ResumeSession(ms) { position -> println("save $id $position") }
            continue
        }
        // Deliver even late callbacks to the original, already retired session.
        val session = opens.getValue(id)
        when (op) {
            "playing" -> session.playing()
            "sample" -> session.sample(ms)
            "seek" -> session.seek(ms)
            "stop" -> session.stop(ms)
            "ended" -> session.ended()
            else -> error(op)
        }
    }
}
