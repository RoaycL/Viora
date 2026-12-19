pluginManagement {
    repositories {
        google {
            content {
                includeGroupByRegex("com[.]android(.*)")
                includeGroupByRegex("androidx[.].*")
                includeGroupByRegex("com[.]google[.](android|testing)[.].*")
            }
        }
        if (System.getenv("VIORA_MAVEN_CENTRAL_MIRROR") == "google-cloud") {
            // Official Google Cloud Storage mirror of Maven Central, CI only.
            maven("https://maven-central.storage-download.googleapis.com/maven2/")
        } else mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google {
            content {
                includeGroupByRegex("com[.]android(.*)")
                includeGroupByRegex("androidx[.].*")
                includeGroupByRegex("com[.]google[.](android|testing)[.].*")
            }
        }
        if (System.getenv("VIORA_MAVEN_CENTRAL_MIRROR") == "google-cloud") {
            // Official Google Cloud Storage mirror of Maven Central, CI only.
            maven("https://maven-central.storage-download.googleapis.com/maven2/")
        } else mavenCentral()
    }
}

rootProject.name = "VioraNativeTV"
include(":app")
