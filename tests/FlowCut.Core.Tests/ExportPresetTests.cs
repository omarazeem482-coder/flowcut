using FlowCut.Core.Export;
using Xunit;

namespace FlowCut.Core.Tests;

public class ExportPresetTests
{
    [Fact]
    public void All_presets_have_valid_dimensions_and_unique_ids()
    {
        var ids = new HashSet<string>();
        foreach (var p in ExportPresets.All)
        {
            Assert.True(p.Width > 0 && p.Height > 0, p.Name);
            Assert.True(ids.Add(p.Id), "duplicate id " + p.Id);
            Assert.Equal(p, ExportPresets.Find(p.Id));
        }
        Assert.True(ExportPresets.All.Count >= 14);
    }

    [Fact]
    public void New_presets_exist()
    {
        foreach (var id in new[] { "yt1440", "yt720", "x", "small", "gifhq" })
            Assert.NotNull(ExportPresets.Find(id));
    }
}
