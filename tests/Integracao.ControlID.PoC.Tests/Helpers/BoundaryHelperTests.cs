using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public class BoundaryHelperTests
{
    private sealed record Item(long ItemId, string Label);

    [Fact]
    public void Missing_file_name_is_rejected_even_when_empty_extension_is_listed()
    {
        Assert.False(FileHelper.IsExtensionAllowed(null!, ".png", ""));
    }

    [Fact]
    public void Mvc_envelopes_keep_data_and_diagnostics_separate()
    {
        var item = new Item(42, "Operação");
        var success = Assert.IsType<JsonResult>(ApiResponseHelper.Success(item, "OK"));
        Assert.Equal(200, success.StatusCode);
        Assert.Equal("application/json", success.ContentType);
        var json = JsonSerializer.SerializeToElement(success.Value, JsonSerializerOptions.Web);
        Assert.True(json.GetProperty("success").GetBoolean());
        Assert.Equal("OK", json.GetProperty("message").GetString());
        Assert.Equal(item, json.GetProperty("data").Deserialize<Item>(JsonSerializerOptions.Web));
        Assert.False(json.TryGetProperty("details", out _));

        var failure = Assert.IsType<JsonResult>(ApiResponseHelper.Error("Conflito", 409, new { Code = "duplicate" }));
        Assert.Equal(409, failure.StatusCode);
        Assert.Equal("application/json", failure.ContentType);
        var error = JsonSerializer.SerializeToElement(failure.Value, JsonSerializerOptions.Web);
        Assert.False(error.GetProperty("success").GetBoolean());
        Assert.Equal("Conflito", error.GetProperty("message").GetString());
        Assert.Equal("duplicate", error.GetProperty("details").GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("data", out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Non_mvc_json_preserves_nulls_camel_case_and_requested_layout(bool indented)
    {
        var data = new Item(3, "A & B");
        var serialized = ApiResponseHelper.ToJson(data, indented);
        Assert.Equal(indented, serialized.Contains('\n'));
        using var value = JsonDocument.Parse(serialized);
        using var envelope = JsonDocument.Parse(ApiResponseHelper.CustomResponse(true, null, data));
        Assert.Equal(3, value.RootElement.GetProperty("itemId").GetInt64());
        Assert.Equal(JsonValueKind.Null, envelope.RootElement.GetProperty("message").ValueKind);
        Assert.True(envelope.RootElement.GetProperty("success").GetBoolean());
        Assert.True(JsonElement.DeepEquals(value.RootElement, envelope.RootElement.GetProperty("data")));
    }

    [Fact]
    public void Session_removal_and_clear_do_not_affect_other_sessions()
    {
        var first = new TestSession();
        var second = new TestSession();
        var item = new Item(8, "Exemplo");
        Assert.Null(SessionHelper.GetObjectFromJson<Item>(first, "item"));
        Assert.False(SessionHelper.IsAuthenticated(first));
        SessionHelper.SetObjectAsJson(first, "item", item);
        SessionHelper.SetString(second, "item", "independent");
        SessionHelper.SetString(first, "IsAuthenticated", "true");
        Assert.Equal(item, SessionHelper.GetObjectFromJson<Item>(first, "item"));
        Assert.True(SessionHelper.Contains(first, "item"));
        SessionHelper.Remove(first, "item");
        Assert.False(SessionHelper.Contains(first, "item"));
        Assert.True(SessionHelper.IsAuthenticated(first));
        SessionHelper.SetString(first, "custom", "false");
        Assert.False(SessionHelper.IsAuthenticated(first, "custom"));
        SessionHelper.Clear(first);
        Assert.Empty(first.Keys);
        Assert.Equal("independent", SessionHelper.GetString(second, "item"));
        Assert.Throws<JsonException>(() => SessionHelper.GetObjectFromJson<Item>(second, "item"));
    }

    [Fact]
    public async Task Saving_a_bare_file_name_does_not_require_a_parent_directory()
    {
        var name = $"poc-file-{Guid.NewGuid():N}.tmp";
        try
        {
            await FileHelper.SaveFileAsync(name, [17, 21]);
            Assert.Equal(new byte[] { 17, 21 }, await File.ReadAllBytesAsync(name, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(name);
        }
    }

    [Fact]
    public async Task File_round_trip_creates_missing_directory_replaces_bytes_and_reports_missing_file()
    {
        var root = Directory.CreateTempSubdirectory("poc-helper-");
        var directory = Path.Combine(root.FullName, "files");
        var path = Path.Combine(directory, "sample.bin");
        try
        {
            await FileHelper.SaveFileAsync(path, [0, 255, 127]);
            Assert.Equal(new byte[] { 0, 255, 127 }, await FileHelper.ReadFileAsync(path));
            await FileHelper.SaveFileAsync(path, [1]);
            Assert.Equal(new byte[] { 1 }, await FileHelper.ReadFileAsync(path));
            FileHelper.DeleteFile(path);
            FileHelper.DeleteFile(path);
            var failure = await Assert.ThrowsAsync<FileNotFoundException>(() => FileHelper.ReadFileAsync(path));
            Assert.Equal(path, failure.FileName);
            Directory.Delete(directory);
            FileHelper.EnsureDirectoryExists(directory);
            Assert.True(Directory.Exists(directory));
            FileHelper.EnsureDirectoryExists(directory);
            Assert.True(Directory.Exists(directory));
        }
        finally
        {
            File.Delete(path);
            if (Directory.Exists(directory))
                Directory.Delete(directory);
            root.Delete();
        }
    }

    [Fact]
    public void Generated_names_drop_original_path_and_preserve_extension()
    {
        var name = Path.Combine("fixture", "file.PNG");
        Assert.Equal("file.PNG", FileHelper.GetSafeFileName(name));
        Assert.True(FileHelper.IsExtensionAllowed(name, ".png"));
        Assert.False(FileHelper.IsExtensionAllowed("file", ".png"));
        Assert.False(FileHelper.IsExtensionAllowed("file.png.txt", ".png"));
        Assert.True(FileHelper.IsFileSizeAllowed(1024, 1024));
        Assert.False(FileHelper.IsFileSizeAllowed(1025, 1024));
        var result = FileHelper.GenerateUniqueFileName(name);
        Assert.Equal(Path.GetFileName(result), result);
        Assert.Equal(".PNG", Path.GetExtension(result));
        Assert.True(Guid.TryParseExact(Path.GetFileNameWithoutExtension(result), "N", out _));
        Assert.NotEqual(result, FileHelper.GenerateUniqueFileName(name));
    }
}
