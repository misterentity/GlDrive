using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlDrive.Config;

/// <summary>
/// Settings files no longer carry the control API token, but most of the app treats a
/// freshly read settings file as the truth. Filling the value in here keeps every typed
/// read (config_patch, restore, backup, recovery) from seeing an empty token and minting
/// or publishing a replacement.
/// </summary>
internal sealed class ControlTokenJsonConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var saved = reader.GetString() ?? "";
        return saved.Length > 0 ? saved : CredentialStore.GetControlToken() ?? "";
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
