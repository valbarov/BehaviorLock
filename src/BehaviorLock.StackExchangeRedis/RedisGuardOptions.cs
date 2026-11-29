using System.Text;

namespace BehaviorLock;

/// <summary>The options of the guard for StackExchange.Redis.</summary>
public sealed class RedisGuardOptions
{
    /// <summary>
    /// Turns a key or a channel name into its shape, the form that the profile holds. All keys that an
    /// endpoint may use in one command must give the same shape, or each of them needs its own entry.
    /// The default is <see cref="RedisKeyShape.Default"/>.
    /// <para>
    /// Set it when the keys of the app do not fit the default, for example when a part of a key is a user
    /// name without digits. The function must give the same result for the same key each time.
    /// </para>
    /// </summary>
    public Func<string, string> KeyShape { get; set; } = RedisKeyShape.Default;
}

/// <summary>The default way to reduce a Redis key to its shape.</summary>
public static class RedisKeyShape
{
    // A longer part is a value, for example a token, and not a name that a developer wrote.
    private const int LongestName = 32;

    /// <summary>
    /// Divides the key at each <c>:</c>. A part stays as it is when it looks like a name: at most 32 letters,
    /// with <c>_</c>, <c>-</c> and <c>.</c>. Every other part becomes <c>?</c>, for example a part with a digit.
    /// So <c>user:42:cart</c> and <c>user:7:cart</c> both give <c>user:?:cart</c>.
    /// <para>
    /// The braces of a cluster hash tag are ignored: <c>{user:42}:cart</c> gives the same shape.
    /// An empty key gives <c>(empty)</c>.
    /// </para>
    /// </summary>
    public static string Default(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (key.Length == 0)
        {
            return "(empty)";
        }

        var shape = new StringBuilder(key.Length);
        var start = 0;
        for (var i = 0; i <= key.Length; i++)
        {
            if (i < key.Length && key[i] != ':')
            {
                continue;
            }

            AppendPart(shape, key.AsSpan(start, i - start));
            if (i < key.Length)
            {
                shape.Append(':');
            }

            start = i + 1;
        }

        return shape.ToString();
    }

    private static void AppendPart(StringBuilder shape, ReadOnlySpan<char> part)
    {
        var from = shape.Length;
        foreach (var character in part)
        {
            if (character is '{' or '}')
            {
                continue;
            }

            if (!(char.IsAsciiLetter(character) || character is '_' or '-' or '.') || shape.Length - from == LongestName)
            {
                shape.Length = from;
                shape.Append('?');
                return;
            }

            shape.Append(character);
        }
    }
}
