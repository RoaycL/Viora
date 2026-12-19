plugins {
    // Android Gradle Plugin 9 includes Kotlin.
    id("com.android.application") version "9.1.0"
}

android {
    namespace = "com.viora.nativeplayer.tv"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.viora.nativeplayer.tv"
        minSdk = 24
        targetSdk = 36
        versionCode = 2
        versionName = "0.2.0"
        testInstrumentationRunner = "com.viora.nativeplayer.tv.NativePlaybackSmoke"
    }

    sourceSets.getByName("main").jniLibs.directories.add(layout.buildDirectory.dir("viora-rust/jniLibs").get().asFile.absolutePath)
    sourceSets.getByName("debug").jniLibs.directories.add(
        layout.buildDirectory.dir("viora-rust/debugJniLibs").get().asFile.absolutePath
    )

    sourceSets.getByName("androidTest").assets.directories.add(
        layout.projectDirectory.dir("../../fixtures/media").asFile.absolutePath
    )

    // JVM tests call the same JNI bridge using the host (not Android) shared library.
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
    implementation("androidx.media3:media3-exoplayer:1.11.1")
    implementation("androidx.media3:media3-ui:1.11.1")
    testImplementation("junit:junit:4.13.2")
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
        systemProperty("viora.paths.bridge", layout.buildDirectory.file("viora-rust/host/libviora_paths.so").get().asFile.absolutePath)
    }
}
