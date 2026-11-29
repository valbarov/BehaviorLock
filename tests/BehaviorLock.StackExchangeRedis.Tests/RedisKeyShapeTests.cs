namespace BehaviorLock.StackExchangeRedis.Tests;

/// <summary>The default shape of a key keeps the parts that look like names and replaces the values.</summary>
public sealed class RedisKeyShapeTests
{
    [Theory]
    [InlineData("user:42", "user:?")]
    [InlineData("user:42:cart", "user:?:cart")]
    [InlineData("user:7:cart", "user:?:cart")]
    [InlineData("session:3f2b8c1e-9d4a-4b7e-8f1a-2c3d4e5f6a7b", "session:?")]
    [InlineData("email:alice@example.com", "email:?")]
    [InlineData("rate:10.0.0.1:2026-11-29", "rate:?:?")]
    [InlineData("cache.products", "cache.products")]
    [InlineData("lock:order_items", "lock:order_items")]
    [InlineData("feature-flags", "feature-flags")]
    [InlineData("42", "?")]
    [InlineData("a::b", "a::b")]
    [InlineData("a:", "a:")]
    [InlineData(":", ":")]
    [InlineData("", "(empty)")]
    [InlineData("naïve:1", "?:?")]
    [InlineData("key with space", "?")]
    [InlineData("key\nline", "?")]
    public void A_key_is_reduced_to_its_shape(string key, string shape)
    {
        Assert.Equal(shape, RedisKeyShape.Default(key));
    }

    [Theory]
    [InlineData("{user:42}:cart", "user:?:cart")]
    [InlineData("{orders}:7", "orders:?")]
    public void The_braces_of_a_cluster_hash_tag_are_ignored(string key, string shape)
    {
        Assert.Equal(shape, RedisKeyShape.Default(key));
    }

    [Fact]
    public void A_long_part_is_a_value_and_not_a_name()
    {
        // A token can have letters only. Its length shows that no developer wrote it.
        Assert.Equal("token:" + new string('a', 32), RedisKeyShape.Default("token:" + new string('a', 32)));
        Assert.Equal("token:?", RedisKeyShape.Default("token:" + new string('a', 33)));
    }

    [Fact]
    public void A_key_that_an_attacker_chose_does_not_get_the_shape_of_a_legal_key()
    {
        var legal = RedisKeyShape.Default("page:12");

        Assert.NotEqual(legal, RedisKeyShape.Default("admin:token"));
        Assert.NotEqual(legal, RedisKeyShape.Default("page:12:draft"));
        Assert.NotEqual(legal, RedisKeyShape.Default("session:12"));
    }

    [Fact]
    public void A_part_that_is_a_name_without_a_digit_stays_as_it_is()
    {
        // Known limit: a user name looks like a name. Such an app sets its own KeyShape.
        Assert.Equal("user:alice", RedisKeyShape.Default("user:alice"));
    }
}
