using Syzygy.Client;
using Syzygy.Core;

namespace Syzygy.Client.Tests;

public class WalkTests
{
    [Fact]
    public async Task Parents_are_listed_after_their_own_parent_was_handled()
    {
        // root -> f0..f4, each fN -> g(N)0..g(N)2 (folders)
        var kids = new Dictionary<string, List<CloudItem>> { ["root"] = [] };
        CloudItem F(string id, string p) => new(id, p, id, true, 0, default, default, "v");
        for (var i = 0; i < 5; i++)
        {
            kids["root"].Add(F($"f{i}", "root"));
            kids[$"f{i}"] = [.. Enumerable.Range(0, 3).Select(j => F($"g{i}{j}", $"f{i}"))];
            foreach (var g in kids[$"f{i}"]) kids[g.Id] = [];
        }
        var handled = new List<string>();
        var rng = new Random(1);

        await Pure.WalkTreeAsync("root", async (id, ct) =>
        {
            lock (handled) Assert.True(id == "root" || handled.Contains(kids.Single(k => k.Value.Any(c => c.Id == id)).Key), $"{id} listed before parent handled");
            await Task.Delay(rng.Next(1, 20), ct);
            return kids[id];
        }, (id, _) => { lock (handled) handled.Add(id); }, 4, default);

        Assert.Equal(21, handled.Count);
        Assert.Equal("root", handled[0]);
    }

    [Fact]
    public async Task Listing_failure_propagates_the_original_error()
    {
        var ex = await Assert.ThrowsAsync<IOException>(() => Pure.WalkTreeAsync("root",
            (id, ct) => id == "root"
                ? Task.FromResult<IReadOnlyList<CloudItem>>([new("a", "root", "a", true, 0, default, default, "v"), new("b", "root", "b", true, 0, default, default, "v")])
                : throw new IOException("boom"),
            (_, _) => { }, 4, default));
        Assert.Equal("boom", ex.Message);
    }
}
