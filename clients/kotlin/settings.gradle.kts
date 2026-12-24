pluginManagement {
    repositories {
        gradlePluginPortal()
        mavenCentral()
    }
}

dependencyResolutionManagement {
    repositoriesMode = RepositoriesMode.FAIL_ON_PROJECT_REPOS
    repositories {
        mavenCentral()
        // R8, the shrinker of Android builds, for the test of a shrunk app. Its releases are files, without metadata.
        exclusiveContent {
            forRepository {
                ivy("https://storage.googleapis.com/r8-releases/raw") {
                    patternLayout { artifact("[revision]/[module].jar") }
                    metadataSources { artifact() }
                }
            }
            filter { includeGroup("com.android.tools.r8") }
        }
    }
}

rootProject.name = "grainwire-client"
