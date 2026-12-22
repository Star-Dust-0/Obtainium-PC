using ObtainiumPC.Services.Http;
using ObtainiumPC.Sources.GitHub;
using Xunit;

namespace ObtainiumPC.Tests;

/// Phase 1.1: one client per kind for the whole process, and a bounded ETag store.
public class SharedHttpClientTests
{
    [Fact]
    public void CreateClient_returns_the_same_shared_instances()
    {
        Assert.Same(ObtainiumHttp.CreateClient(), ObtainiumHttp.CreateClient());
        Assert.Same(ObtainiumHttp.CreateClient(true), ObtainiumHttp.SharedClient);
        Assert.Same(ObtainiumHttp.CreateClient(false), ObtainiumHttp.SharedNoRedirectClient);
        Assert.NotSame(ObtainiumHttp.SharedClient, ObtainiumHttp.SharedNoRedirectClient);
    }

    [Fact]
    public void Asking_for_a_client_never_builds_another_handler()
    {
        _ = ObtainiumHttp.SharedClient; // force the two shared clients to exist
        _ = ObtainiumHttp.SharedNoRedirectClient;
        var built = ObtainiumHttp.HandlersBuilt;
        for (var i = 0; i < 500; i++)
        {
            ObtainiumHttp.CreateClient();
            ObtainiumHttp.CreateClient(false);
        }
        Assert.Equal(built, ObtainiumHttp.HandlersBuilt);
        Assert.Equal(2, built);
    }

    [Fact]
    public void The_shared_client_sets_the_user_agent_exactly_once()
    {
        // Sources used to add it again in their constructors; on a shared client that accumulates
        // one duplicate per source built.
        Assert.Equal(new[] { "Obtainium-PC" }, ObtainiumHttp.SharedClient.DefaultRequestHeaders.UserAgent.Select(p => p.Product.Name).ToArray());
    }
}

public class EtagCacheTests
{
    [Fact]
    public void Stored_entries_are_returned()
    {
        var c = new EtagCache(4);
        c.Set("k", "\"e1\"", "body");
        Assert.True(c.TryGet("k", out var etag, out var body));
        Assert.Equal("\"e1\"", etag);
        Assert.Equal("body", body);
        Assert.False(c.TryGet("missing", out _, out _));
    }

    [Fact]
    public void The_least_recently_used_entry_is_evicted_at_the_capacity()
    {
        var c = new EtagCache(2);
        c.Set("a", "\"1\"", "A");
        c.Set("b", "\"2\"", "B");
        c.Set("c", "\"3\"", "C"); // evicts "a"
        Assert.False(c.TryGet("a", out _, out _));
        Assert.True(c.TryGet("b", out _, out _));
        Assert.True(c.TryGet("c", out _, out _));
        Assert.Equal(2, c.Count);
    }

    [Fact]
    public void Reading_an_entry_makes_it_the_most_recent()
    {
        var c = new EtagCache(2);
        c.Set("a", "\"1\"", "A");
        c.Set("b", "\"2\"", "B");
        Assert.True(c.TryGet("a", out _, out _)); // "a" is now most recent
        c.Set("c", "\"3\"", "C");                 // evicts "b", not "a"
        Assert.True(c.TryGet("a", out _, out _));
        Assert.False(c.TryGet("b", out _, out _));
    }

    [Fact]
    public void Updating_an_existing_key_does_not_grow_the_cache()
    {
        var c = new EtagCache(2);
        c.Set("a", "\"1\"", "A");
        c.Set("a", "\"2\"", "A2");
        Assert.Equal(1, c.Count);
        Assert.True(c.TryGet("a", out var etag, out var body));
        Assert.Equal("\"2\"", etag);
        Assert.Equal("A2", body);
    }

    [Fact]
    public void A_tiny_capacity_still_keeps_the_newest_entry()
    {
        var c = new EtagCache(1);
        c.Set("a", "\"1\"", "A");
        c.Set("b", "\"2\"", "B");
        Assert.Equal(1, c.Count);
        Assert.True(c.TryGet("b", out _, out _));
        Assert.False(c.TryGet("a", out _, out _));
    }
}
