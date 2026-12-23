using System.Text.Json.Nodes;
using Xunit;

namespace ModelRouter.Tests;

public class MediaTests
{
    [Fact] public void NoMessages() => Assert.False(Media.Has(JsonNode.Parse("{\"model\":\"x\"}")));
    [Fact] public void StringContent() => Assert.False(Media.Has(JsonNode.Parse("{\"messages\":[{\"content\":\"hi\"}]}")));
    [Theory]
    [InlineData("image_url")] [InlineData("input_image")] [InlineData("image")]
    [InlineData("video_url")] [InlineData("input_video")]
    public void MediaPart(string type) =>
        Assert.True(Media.Has(JsonNode.Parse($"{{\"messages\":[{{\"content\":[{{\"type\":\"{type}\"}}]}}]}}")));
    [Fact] public void DocumentImageSource() =>
        Assert.True(Media.Has(JsonNode.Parse("{\"messages\":[{\"content\":[{\"type\":\"document\",\"source\":{\"media_type\":\"image/png\"}}]}]}")));
    [Fact] public void NonDictParts() => Assert.False(Media.Has(JsonNode.Parse("{\"messages\":[{\"content\":[\"x\",1]}]}")));
    [Fact] public void GeminiInlineVideo() =>
        Assert.True(Media.Has(JsonNode.Parse("{\"contents\":[{\"parts\":[{\"inlineData\":{\"mimeType\":\"video/mp4\",\"data\":\"AAA\"}}]}]}")));
    [Fact] public void GeminiInlineImage() =>
        Assert.True(Media.Has(JsonNode.Parse("{\"contents\":[{\"parts\":[{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"AAA\"}}]}]}")));
    [Fact] public void GeminiFileDataVideo() =>
        Assert.True(Media.Has(JsonNode.Parse("{\"contents\":[{\"parts\":[{\"fileData\":{\"mimeType\":\"video/webm\",\"fileUri\":\"https://x/v\"}}]}]}")));
    [Fact] public void GeminiTextOnly() =>
        Assert.False(Media.Has(JsonNode.Parse("{\"contents\":[{\"parts\":[{\"text\":\"hi\"},{\"inlineData\":{\"mimeType\":\"audio/wav\",\"data\":\"AAA\"}}]}]}")));
}
