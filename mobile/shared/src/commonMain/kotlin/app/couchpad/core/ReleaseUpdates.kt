package app.couchpad.core

import io.ktor.client.HttpClient
import io.ktor.client.request.get
import io.ktor.client.request.header
import io.ktor.client.statement.bodyAsText
import io.ktor.http.isSuccess
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject

internal data class AppUpdate(val version: String, val url: String)

internal suspend fun checkForAppUpdate(): AppUpdate? = withTimeout(10_000) {
    val client = HttpClient()
    try {
        val response = client.get("https://api.github.com/repos/we1t0r/couchpad/releases/latest") {
            header("Accept", "application/vnd.github+json")
            header("User-Agent", "Couchpad/${Protocol.APP_VERSION}")
        }
        check(response.status.isSuccess())
        val release = ProtocolJson.parseToJsonElement(response.bodyAsText()) as JsonObject
        val tag = requireNotNull(release.str("tag_name"))
        require(tag.startsWith('v'))
        val latest = tag.drop(1)
        val available = versionParts(latest)
        val current = versionParts(Protocol.APP_VERSION)
        val difference = available.indices.firstOrNull { available[it] != current[it] }
        if (difference == null || available[difference] < current[difference])
            return@withTimeout null

        val assets = release["assets"] as? JsonArray
        check(assets?.any {
            val asset = it as? JsonObject ?: return@any false
            asset.str("name") == "Couchpad-$latest.apk" && asset.str("state") == "uploaded"
        } == true)
        AppUpdate(latest, "https://github.com/we1t0r/couchpad/releases/tag/$tag")
    } finally {
        client.close()
    }
}

private fun versionParts(version: String): List<Int> {
    require(Regex("""[0-9]+(?:\.[0-9]+){1,3}""").matches(version))
    val parts = version.split('.').map(String::toInt)
    return List(4) { parts.getOrElse(it) { 0 } }
}
