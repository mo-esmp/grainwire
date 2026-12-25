import org.jetbrains.kotlin.gradle.dsl.JvmTarget
import org.jetbrains.kotlin.gradle.dsl.KotlinVersion

plugins {
    alias(libs.plugins.kotlin.jvm)
    alias(libs.plugins.kotlin.serialization)
    alias(libs.plugins.animalsniffer)
    `java-library`
}

group = "dev.grainwire"
version = "0.1.0"

kotlin {
    explicitApi()
    coreLibrariesVersion = libs.versions.kotlin.library.get()
    compilerOptions {
        jvmTarget = JvmTarget.JVM_11
        languageVersion = KotlinVersion.KOTLIN_2_4
        apiVersion = KotlinVersion.KOTLIN_2_4
        allWarningsAsErrors = true
        freeCompilerArgs.add("-Xjdk-release=11")
    }
}

tasks.withType<JavaCompile>().configureEach { options.release = 11 }

dependencies {
    api(libs.coroutines.core)
    api(libs.serialization.json)
    implementation(libs.hivemq.mqtt.client)
    implementation(libs.netty.codec.http)
    signature(variantOf(libs.android.api24) { artifactType("signature") })

    testImplementation(libs.junit.jupiter)
    testImplementation(libs.coroutines.test)
    testRuntimeOnly(libs.junit.launcher)
}

// The classes and methods of Android 7.0 (API 24): anything the library uses beyond them fails the build.
animalsniffer { sourceSets = listOf(project.sourceSets.main.get()) }

// ---------------------------------------------------------------- an app that is shrunk, as Android apps are

val shrunkApp = sourceSets.create("shrunkApp")
val r8 = configurations.create("r8")

dependencies {
    "shrunkAppImplementation"(project(path))
    r8(libs.r8)
}

val shrunkJar = layout.buildDirectory.file("shrunk/app.jar")
val shrink = tasks.register<JavaExec>("shrink") {
    description = "Shrinks the app of src/shrunkApp with R8 and the rules the libraries bring along."
    val rules = file("src/shrunkApp/rules.pro")
    val classes = shrunkApp.output.classesDirs.asFileTree.matching { include("**/*.class") }
    val jars = shrunkApp.runtimeClasspath.filter { it.extension == "jar" }
    val jdk = javaLauncher.map { it.metadata.installationPath }
    val shrunk = shrunkJar
    inputs.files(rules, classes, jars)
    outputs.file(shrunk)
    classpath = r8
    mainClass = "com.android.tools.r8.R8"
    argumentProviders.add {
        val options = listOf("--release", "--classfile", "--lib", "${jdk.get()}", "--pg-conf", rules.path)
        options + listOf("--output", shrunk.get().asFile.path) + (classes + jars).map { it.path }
    }
}

tasks.test {
    useJUnitPlatform()
    // The tests also depend on the server they talk to and on the files in docs/, so an earlier result never stands in.
    outputs.upToDateWhen { false }
    outputs.doNotCacheIf("the tests run against a server") { true }
    inputs.files(shrink)
    systemProperty("shrunkApp", shrunkJar.get().asFile.path)
}
