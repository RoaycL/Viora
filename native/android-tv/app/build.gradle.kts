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
