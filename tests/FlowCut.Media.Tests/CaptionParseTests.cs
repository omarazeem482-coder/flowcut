using FlowCut.Media;
using Xunit;

namespace FlowCut.Media.Tests;

public class CaptionParseTests
{
    static string Seg(string text, int from, int to) =>
        $"{{\"text\":\"{text}\",\"offsets\":{{\"from\":{from},\"to\":{to}}}}}";

    static string Json(params string[] segs) =>
        "{\"transcription\":[" + string.Join(",", segs) + "]}";

    [Fact]
    public void Music_tag_split_into_tokens_is_fully_dropped()
    {
        // whisper with -ml 1 emits "[", "Music", "]" as separate tokens.
        var json = Json(Seg("[", 0, 100), Seg("Music", 100, 500), Seg("]", 500, 600));
        var words = Transcriber.ParseWhisperJson(json);
        Assert.Empty(words);
    }

    [Fact]
    public void Bracketed_and_parenthesised_tags_are_dropped()
    {
        var json = Json(Seg("[BLANK_AUDIO]", 0, 100), Seg("(applause)", 100, 200), Seg("[Music]", 200, 300));
        Assert.Empty(Transcriber.ParseWhisperJson(json));
    }

    [Fact]
    public void Real_speech_is_kept()
    {
        var json = Json(Seg(" Hello", 0, 400), Seg(" world", 400, 800));
        var words = Transcriber.ParseWhisperJson(json);
        Assert.Equal(2, words.Count);
        Assert.Equal("Hello", words[0].Text);
        Assert.Equal("world", words[1].Text);
    }

    [Fact]
    public void Lyrics_between_music_notes_are_kept_without_the_glyphs()
    {
        // whisper wraps singing in note glyphs: "♪", "singing", "♪"
        var json = Json(Seg("♪", 0, 100), Seg(" singing", 100, 500), Seg("♪", 500, 600));
        var words = Transcriber.ParseWhisperJson(json);
        Assert.Single(words);
        Assert.Equal("singing", words[0].Text);
    }

    [Fact]
    public void The_word_music_as_a_real_lyric_is_kept()
    {
        var json = Json(Seg(" I", 0, 200), Seg(" love", 200, 400), Seg(" music", 400, 700));
        var words = Transcriber.ParseWhisperJson(json);
        Assert.Equal(3, words.Count);
        Assert.Equal("music", words[2].Text);
    }
}
