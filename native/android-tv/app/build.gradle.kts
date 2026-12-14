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
    implementation("androidx.activity:activity:1.10.1")
    implementation("androidx.media3:media3-exoplayer:1.10.1")
    implementation("androidx.media3:media3-ui:1.10.1")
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
