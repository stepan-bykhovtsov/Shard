plugins {
    id("java")
    id("jacoco")
    id("org.jetbrains.kotlin.jvm") version "2.4.0"
    id("org.jetbrains.intellij.platform") version "2.20.1"
    id("info.solidsoft.pitest") version "1.19.0"
}

group = "dev.shard"
version = providers.gradleProperty("pluginVersion").orElse("0.1.0").get()

repositories {
    mavenCentral()
    intellijPlatform {
        defaultRepositories()
    }
}

kotlin {
    jvmToolchain(25)
}

dependencies {
    intellijPlatform {
        intellijIdea("2026.2.4")
        testFramework(org.jetbrains.intellij.platform.gradle.TestFrameworkType.Platform)
    }

    testImplementation("org.junit.jupiter:junit-jupiter-api:5.14.4")
    testRuntimeOnly("org.junit.jupiter:junit-jupiter-engine:5.14.4")
    testImplementation("junit:junit:4.13.2")
    testRuntimeOnly("org.junit.vintage:junit-vintage-engine:5.14.4")
}

intellijPlatform {
    pluginConfiguration {
        id = "dev.shard.lang"
        name = "Shard Language"
        version = project.version.toString()
        description = "Language support for the Shard programming language: file type, lexical syntax highlighting, customizable color settings, brace matching, line/block commenting, and code formatting."
        ideaVersion {
            sinceBuild = "262"
        }
    }
}

jacoco {
    toolVersion = "0.8.14"
}

pitest {
    pitestVersion.set("1.22.1")
    junit5PluginVersion.set("1.2.3")
    targetClasses.set(setOf("dev.shard.intellij.*"))
    targetTests.set(setOf("dev.shard.intellij.*"))
    avoidCallsTo.set(setOf("kotlin.jvm.internal"))
    // Keep 1 worker thread because IntelliJ BasePlatformTestCase shares a single sandbox VFS/index directory.
    threads.set(1)
    // Allow enough constant timeout for a restarted minion to cold-boot the headless IntelliJ Platform (~10-12s).
    timeoutConstInMillis.set(15000)
    outputFormats.set(setOf("XML", "HTML"))
    timestampedReports.set(false)
}

tasks.test {
    useJUnitPlatform()
    testLogging {
        events("passed", "skipped", "failed")
        showStandardStreams = false
    }
    configure<JacocoTaskExtension> {
        isIncludeNoLocationClasses = true
        excludes = listOf("jdk.internal.*")
    }
    finalizedBy(tasks.jacocoTestReport)
}

tasks.jacocoTestReport {
    dependsOn(tasks.test)
    classDirectories.setFrom(tasks.named("instrumentCode"))
    reports {
        xml.required.set(true)
        html.required.set(true)
    }
}

tasks.withType<info.solidsoft.gradle.pitest.PitestTask>().configureEach {
    dependsOn("prepareTest")
    val testTaskProvider = tasks.test
    additionalClasspath.from(
        provider {
            testTaskProvider.get().classpath.filter { file ->
                !file.name.startsWith("Shard.IntelliJ-") &&
                    !file.absolutePath.contains("instrumentTestCode")
            }
        }
    )
    childProcessJvmArgs.set(
        provider {
            val testTask = testTaskProvider.get()
            val forwardedArgs = mutableListOf<String>()
            testTask.jvmArgumentProviders.forEach { argProvider ->
                argProvider.asArguments()
                    .filterNot { it.contains("jacocoagent") }
                    .forEach { forwardedArgs.add(it) }
            }
            testTask.systemProperties.forEach { (k, v) ->
                if (v != null) {
                    forwardedArgs.add("-D$k=$v")
                }
            }
            forwardedArgs.distinct()
        }
    )
}
