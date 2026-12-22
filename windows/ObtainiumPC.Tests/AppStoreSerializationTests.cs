using System.Text.Json;
using ObtainiumPC.Models;
using ObtainiumPC.Services.Settings;
using ObtainiumPC.Services.Store;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 5 (test checklist): the disk serializer has a fast path for apps with no credentials,
/// and encrypts only credential values on the way out. Credentials stay clear in memory.
public class AppStoreSerializationTests
{
    private static TrackedApp App(string id, string? creds = null)
    {
        var app = new TrackedApp { Id = id, Url = "https://github.com/acme/" + id, Name = id };
        if (creds != null) app.SetSetting("token-creds", creds);
        return app;
    }

    [Fact]
    public void An_app_without_credentials_is_written_as_plain_json()
    {
        var json = AppStore.SerializeForDisk(new List<TrackedApp> { App("alpha"), App("beta") });
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Contains("alpha", json);
        Assert.Contains("beta", json);
        // Nothing was rewritten: the fast path returns the plain serialization as-is.
        Assert.DoesNotContain("-creds", json);
    }

    [Fact]
    public void Serializing_the_same_list_twice_gives_the_same_text()
    {
        var apps = new List<TrackedApp> { App("alpha") };
        Assert.Equal(AppStore.SerializeForDisk(apps), AppStore.SerializeForDisk(apps));
    }

    [Fact]
    public void A_credential_value_is_encrypted_on_disk_only()
    {
        if (!OperatingSystem.IsWindows()) return; // DPAPI is Windows-only; the clear-in-memory half is asserted below
        var app = App("alpha", "super-secret-token");
        var json = AppStore.SerializeForDisk(new List<TrackedApp> { app });
        Assert.DoesNotContain("super-secret-token", json);
        using var doc = JsonDocument.Parse(json);
        // additionalSettings is JSON text inside a JSON string (that is the model's on-disk contract).
        var settings = JsonDocument.Parse(doc.RootElement[0].GetProperty("additionalSettings").GetString()!).RootElement;
        var stored = settings.GetProperty("token-creds").GetString();
        Assert.NotNull(stored);
        Assert.True(SecretProtector.TryUnprotect(stored, out var plain));
        Assert.Equal("super-secret-token", plain);
        // In memory the value the rest of the app reads is still clear.
        Assert.Equal("super-secret-token", app.GetSettingString("token-creds"));
    }

    [Fact]
    public void The_settings_of_an_app_with_credentials_stay_readable_on_disk()
    {
        // additionalSettings is written as JSON text inside a JSON string; the model parses it back.
        // This pins the shape so a change to an object (which the model cannot load) is caught here.
        var app = App("alpha");
        app.LockedSecrets["token-creds"] = "opaque-blob";
        var json = AppStore.SerializeForDisk(new List<TrackedApp> { app });
        using var doc = JsonDocument.Parse(json);
        var raw = doc.RootElement[0].GetProperty("additionalSettings");
        Assert.Equal(JsonValueKind.String, raw.ValueKind);
        var settings = JsonDocument.Parse(raw.GetString()!).RootElement;
        Assert.Equal("opaque-blob", settings.GetProperty("token-creds").GetString());
        // And the round trip through the model keeps the setting.
        var loaded = JsonSerializer.Deserialize<List<TrackedApp>>(json)!;
        Assert.Equal("opaque-blob", loaded[0].GetSettingString("token-creds"));
    }

    [Fact]
    public void A_credential_the_user_cannot_decrypt_is_written_back_unchanged()
    {
        var app = App("alpha");
        app.LockedSecrets["token-creds"] = "opaque-blob-from-another-user";
        var json = AppStore.SerializeForDisk(new List<TrackedApp> { app });
        Assert.Contains("opaque-blob-from-another-user", json);
    }
}
