plugins {
    // Android Gradle Plugin 9 includes Kotlin.
    id("com.android.application") version "9.1.0"
}

// `-Pviora.stableIdentity`: the package that takes over from the stable Flutter app on TV boxes.
// Same application ID and the same certificate as the stable app (android/app/build.gradle.kts,
// keystore/viora-test.jks unless CI injects one), and a versionCode above every stable code
// (stable uses build numbers plus Flutter's per-ABI 1000/2000 offsets), so installing it is an
// ordinary upgrade that keeps the stable app's data. The default build stays the preview package.
val stableIdentity = providers.gradleProperty("viora.stableIdentity").isPresent
val stableTakeoverBase = 100_000

android {
    namespace = "com.viora.nativeplayer.tv"
    compileSdk = 36

    defaultConfig {
        applicationId = if (stableIdentity) "com.viora.viora" else "com.viora.nativeplayer.tv"
        minSdk = 24
        targetSdk = 36
        versionCode = (if (stableIdentity) stableTakeoverBase else 0) + 2
        versionName = "0.2.0"
        testInstrumentationRunner = "com.viora.nativeplayer.tv.NativePlaybackSmoke"
        // The Rust libraries exist only for these; JNA would otherwise add x86/mips folders without them.
        // (With per-ABI splits, the split list does this filtering instead.)
        if (!providers.gradleProperty("viora.abiSplits").isPresent) {
            ndk { abiFilters += listOf("arm64-v8a", "armeabi-v7a", "x86_64") }
        }
    }

    if (stableIdentity) {
        signingConfigs {
            create("stable") {
                val envStore = System.getenv("VIORA_KEYSTORE_PATH")
                storeFile = if (envStore.isNullOrBlank()) rootProject.file("../../android/keystore/viora-test.jks") else File(envStore)
                storePassword = System.getenv("VIORA_KEYSTORE_PASSWORD") ?: "viora-test"
                keyAlias = System.getenv("VIORA_KEY_ALIAS") ?: "viora"
                keyPassword = System.getenv("VIORA_KEY_PASSWORD") ?: "viora-test"
            }
        }
        buildTypes.getByName("release").signingConfig = signingConfigs.getByName("stable")
    }

    // `-Pviora.abiSplits`: one APK per processor type (about a third of the size each) next to
    // nothing else; the default build stays the single three-ABI APK the guard and CI expect.
    // Same versionCode for all: a box only ever installs its own ABI, and moving between the
    // universal and a split package stays an ordinary upgrade.
    splits {
        abi {
            isEnable = providers.gradleProperty("viora.abiSplits").isPresent
            reset()
            include("arm64-v8a", "armeabi-v7a", "x86_64")
            isUniversalApk = false
        }
    }

    sourceSets.getByName("main").jniLibs.directories.add(layout.buildDirectory.dir("viora-rust/jniLibs").get().asFile.absolutePath)
    sourceSets.getByName("debug").jniLibs.directories.add(
        layout.buildDirectory.dir("viora-rust/debugJniLibs").get().asFile.absolutePath
    )

    // Rust engine (network + data for media servers): scripts/native/build-tv-engine.sh writes both.
    sourceSets.getByName("main").jniLibs.directories.add(
        layout.buildDirectory.dir("viora-rust/engineJniLibs").get().asFile.absolutePath
    )
    sourceSets.getByName("main").kotlin.directories.add(
        layout.buildDirectory.dir("viora-rust/kotlin").get().asFile.absolutePath
    )

    // FFmpeg sound decoding (DTS, TrueHD ...): the stable app's own LGPL build and its Media3 glue
    // (android/ffmpeg/build.sh, android/app/src/main/java/androidx/media3/decoder/ffmpeg).
    sourceSets.getByName("main").jniLibs.directories.add(
        layout.projectDirectory.dir("../../../android/app/src/main/jniLibs").asFile.absolutePath
    )
    sourceSets.getByName("main").java.directories.add(
        layout.projectDirectory.dir("../../../android/app/src/main/java").asFile.absolutePath
    )

    sourceSets.getByName("androidTest").assets.directories.add(
        layout.projectDirectory.dir("../../fixtures/media").asFile.absolutePath
    )

    // JVM tests call the same JNI bridge using the host (not Android) shared library.
    // android.util.Log in JVM tests: CI builds carry the built-in TMDB key, whose failures are logged.
    testOptions.unitTests.isReturnDefaultValues = true
    testOptions.unitTests.all {
        it.systemProperty("java.library.path", layout.projectDirectory.dir("../../core/target/release").asFile.absolutePath)
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    // Debug HTTPS probe only: isolate cookies/retries from the global URL handler; strict streaming JSON on JVM and TV.
    debugImplementation("com.squareup.okhttp3:okhttp:4.12.0")
    debugImplementation("com.google.code.gson:gson:2.11.0")
    implementation("androidx.activity:activity:1.10.1")
    // The poster wall: view recycling keeps scrolling smooth on slow TV boxes.
    implementation("androidx.recyclerview:recyclerview:1.4.0")
    implementation("androidx.media3:media3-exoplayer:1.11.1")
    implementation("androidx.media3:media3-ui:1.11.1")
    // libass for ASS/SSA subtitles with their styling and effects (the stable app gets this from mpv).
    // MIT wrapper around libass (ISC); its Media3 version must match ours when upgrading.
    implementation("io.github.peerless2012:ass-media:0.6.0-rc01")
    // Engine bindings (UniFFI): JNA loads libviora_engine.so; suspend calls need coroutines.
    implementation("net.java.dev.jna:jna:5.17.0@aar")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.10.2")
    testImplementation("net.java.dev.jna:jna:5.17.0")
    testImplementation("junit:junit:4.13.2")
    // Android's org.json is a stub in JVM unit tests; EngineBrowser parses settings with it.
    testImplementation("org.json:json:20250517")
}

val verifyVioraRustCore by tasks.registering {
    doLast {
        for (abi in listOf("arm64-v8a", "armeabi-v7a", "x86_64")) {
            val library = layout.buildDirectory.file("viora-rust/jniLibs/$abi/libviora_core.so").get().asFile
            check(library.isFile && library.length() > 0) {
                "Missing Viora Rust core for $abi. Run scripts/native/build-tv-rust.sh before Gradle."
            }
        }
    }
}
tasks.named("preBuild") { dependsOn(verifyVioraRustCore) }

val verifyVioraDebugFixtureJni by tasks.registering {
    doLast {
        for (abi in listOf("arm64-v8a", "armeabi-v7a", "x86_64")) {
            val bridge = layout.buildDirectory.file("viora-rust/debugJniLibs/$abi/libviora_verified_fixture.so").get().asFile
            check(bridge.isFile && bridge.length() > 0) {
                "Missing Viora Debug fixture bridge for $abi. Run scripts/native/build-tv-rust.sh before Gradle."
            }
        }
    }
}
tasks.matching { it.name == "preDebugBuild" }.configureEach { dependsOn(verifyVioraDebugFixtureJni) }

val verifyVioraEngine by tasks.registering {
    doLast {
        for (abi in listOf("arm64-v8a", "armeabi-v7a", "x86_64")) {
            val library = layout.buildDirectory.file("viora-rust/engineJniLibs/$abi/libviora_engine.so").get().asFile
            check(library.isFile && library.length() > 0) {
                "Missing Viora engine for $abi. Run scripts/native/build-tv-engine.sh before Gradle."
            }
        }
        val bindings = layout.buildDirectory.file("viora-rust/kotlin/uniffi/viora_engine/viora_engine.kt").get().asFile
        check(bindings.isFile) { "Missing engine Kotlin bindings. Run scripts/native/build-tv-engine.sh before Gradle." }
    }
}
tasks.named("preBuild") { dependsOn(verifyVioraEngine) }

// Linux host unit tests use precisely the same byte-array JNI adapter and
// Rust path planners as TV. Never put the host shim inside the APK.
val buildProviderTestBridge by tasks.registering(Exec::class) {
    val core = layout.projectDirectory.dir("../../core")
    val host = core.dir("target/release")
    val jdk = file(System.getProperty("java.home")).resolve("include")
    val output = layout.buildDirectory.file("viora-rust/host/libviora_paths.so").get().asFile
    inputs.files(core.file("src/favorite_jni.c"), core.file("src/verified_fixture_jni.c"),
        core.file("include/viora_core.h"), host.file("libviora_core.so"))
    outputs.file(output)
    commandLine(
        "cc", "-std=c11", "-fPIC", "-shared", "-Wl,-z,defs", "-I$jdk", "-I$jdk/linux",
        "-I" + core.dir("include").asFile, core.file("src/favorite_jni.c").asFile,
        core.file("src/verified_fixture_jni.c").asFile,
        "-L" + host.asFile, "-Wl,-rpath," + host.asFile, "-lviora_core", "-o", output,
    )
}
tasks.withType<Test>().matching { it.name == "testDebugUnitTest" }.configureEach {
    if (System.getProperty("os.name").startsWith("Linux", ignoreCase = true)) {
        dependsOn(buildProviderTestBridge)
        val rangeFixture = layout.projectDirectory.file("../../fixtures/https-range-sample.mp4.gz.b64")
        inputs.file(rangeFixture)
        systemProperty("viora.range.fixture", rangeFixture.asFile.absolutePath)
        // Downloaded files keep their Chinese titles; the JVM must read UTF-8 file names as Android does.
        environment("LC_ALL", "C.UTF-8")
        // EngineBrowserTest loads the host build of the engine (build-tv-engine.sh makes it).
        systemProperty("jna.library.path", layout.projectDirectory.dir("../../engine/target/release").asFile.absolutePath)
        systemProperty("viora.engine.host", layout.projectDirectory.file("../../engine/target/release/libviora_engine.so").asFile.absolutePath)
        systemProperty("viora.paths.bridge", layout.buildDirectory.file("viora-rust/host/libviora_paths.so").get().asFile.absolutePath)
    }
}
