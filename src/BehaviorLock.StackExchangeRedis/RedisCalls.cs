using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace BehaviorLock;

/// <summary>
/// Turns one call of a StackExchange.Redis interface into the access that the profile holds, for example
/// <c>redis: StringGet user:?</c>. The access has the name of the method and the shape of each key.
/// <para>
/// The rules read the methods and their parameters when the app runs. They do not name the methods of one
/// version of the client. So a method that a later version adds is checked too, by the same rules.
/// </para>
/// </summary>
internal static class RedisCalls
{
    internal const string Kind = "redis";

    private static readonly ConcurrentDictionary<MethodInfo, Plan> Plans = new();
    private static readonly ConcurrentDictionary<Type, KeyReader?> KeyReaders = new();

    // These methods send no command of their own. A batch or a transaction sends the commands that were
    // added to it, and each of them was checked when it was added.
    private static readonly HashSet<string> NoCommand =
        ["Wait", "WaitAll", "TryWait", "IsConnected", "CreateBatch", "CreateTransaction", "AddCondition"];

    private delegate void KeyReader(object value, List<string> keys);

    private enum PartKind
    {
        Command,
        Script,
        ScriptHash,
        Keys,
    }

    private sealed record Part(int Index, PartKind Kind, KeyReader? Keys);

    /// <summary>A null name means that the method sends no command and is not checked.</summary>
    private sealed record Plan(string? Name, Part[] Parts);

    /// <summary>Returns null for a method that sends no command, for example a property or <c>CreateBatch</c>.</summary>
    public static ResourceAccess? AccessOf(MethodInfo method, object?[] args, Func<string, string> keyShape)
    {
        var plan = Plans.GetOrAdd(method, PlanOf);
        if (plan.Name is null)
        {
            return null;
        }

        if (plan.Parts.Length == 0)
        {
            return new ResourceAccess(Kind, plan.Name);
        }

        var text = new StringBuilder(plan.Name);
        List<string>? keys = null;

        foreach (var part in plan.Parts)
        {
            if (args[part.Index] is not { } value)
            {
                continue;
            }

            switch (part.Kind)
            {
                case PartKind.Command:
                    text.Append(' ').Append(CommandName((string)value));
                    break;

                case PartKind.Script:
                    text.Append(" script:").Append(HashOf(ScriptText(value)));
                    break;

                case PartKind.ScriptHash:
                    text.Append(" sha1:").Append(Convert.ToHexStringLower((byte[])value));
                    break;

                default:
                    (keys ??= []).Clear();
                    part.Keys!(value, keys);
                    AppendShapes(text, keys, keyShape);
                    break;
            }
        }

        return new ResourceAccess(Kind, text.ToString());
    }

    private static Plan PlanOf(MethodInfo method)
    {
        // A property and an event send no command.
        if (method.IsSpecialName)
        {
            return new Plan(null, []);
        }

        var name = method.Name.EndsWith("Async", StringComparison.Ordinal) ? method.Name[..^5] : method.Name;
        var parameters = method.GetParameters();

        // Execute of a batch or a transaction has no command name. Execute of a database has one.
        if (NoCommand.Contains(name) ||
            (name == "Execute" && !parameters.Any(parameter => parameter.ParameterType == typeof(string))))
        {
            return new Plan(null, []);
        }

        var parts = new List<Part>();
        foreach (var parameter in parameters)
        {
            var type = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType;

            if (type == typeof(string) && parameter.Name == "command")
            {
                parts.Add(new Part(parameter.Position, PartKind.Command, null));
            }
            else if ((type == typeof(string) && parameter.Name == "script") || typeof(LuaScript).IsAssignableFrom(type) || typeof(LoadedLuaScript).IsAssignableFrom(type))
            {
                parts.Add(new Part(parameter.Position, PartKind.Script, null));
            }
            else if (type == typeof(byte[]) && parameter.Name == "hash")
            {
                parts.Add(new Part(parameter.Position, PartKind.ScriptHash, null));
            }
            else if (KeyReaderOf(type) is { } reader)
            {
                parts.Add(new Part(parameter.Position, PartKind.Keys, reader));
            }
        }

        return new Plan(name, [.. parts]);
    }

    private static void AppendShapes(StringBuilder text, List<string> keys, Func<string, string> keyShape)
    {
        if (keys.Count == 1)
        {
            text.Append(' ').Append(keyShape(keys[0]));
            return;
        }

        // A list of keys gives each shape once, in a fixed order. So the length of the list does not matter.
        var shapes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            shapes.Add(keyShape(key));
        }

        foreach (var shape in shapes)
        {
            text.Append(' ').Append(shape);
        }
    }

    /// <summary>The name of a raw command, in upper case. A character that no command name has becomes <c>?</c>.</summary>
    private static string CommandName(string command)
    {
        var name = new StringBuilder(Math.Min(command.Length, 64));
        foreach (var character in command.AsSpan(0, Math.Min(command.Length, 64)))
        {
            name.Append(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '|'
                ? char.ToUpperInvariant(character)
                : '?');
        }

        return name.ToString();
    }

    private static string ScriptText(object script) => script switch
    {
        string text => text,
        LuaScript lua => lua.ExecutableScript,
        LoadedLuaScript loaded => loaded.ExecutableScript,
        _ => "",
    };

    /// <summary>A script is code. Its text is too long for the profile, so the profile holds a part of its hash.</summary>
    private static string HashOf(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 8);

    private static KeyReader? KeyReaderOf(Type type) => KeyReaders.GetOrAdd(type, CreateKeyReader);

    /// <summary>Returns null for a type that cannot hold a key or a channel.</summary>
    private static KeyReader? CreateKeyReader(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type == typeof(RedisKey))
        {
            return static (value, keys) => keys.Add((string?)(RedisKey)value ?? "");
        }

        if (type == typeof(RedisChannel))
        {
            return static (value, keys) => keys.Add(((RedisChannel)value).ToString() ?? "");
        }

        // The arguments of a raw command and the parameters of a script. The type is known only at run time.
        if (type == typeof(object))
        {
            return static (value, keys) =>
            {
                if (value.GetType() != typeof(object))
                {
                    KeyReaderOf(value.GetType())?.Invoke(value, keys);
                }
            };
        }

        if (type == typeof(string) || type == typeof(byte[]) || type == typeof(RedisValue) ||
            type.IsPrimitive || type.IsEnum || type.IsPointer || typeof(Delegate).IsAssignableFrom(type))
        {
            return null;
        }

        if (type.IsGenericType && (type.GetGenericTypeDefinition() == typeof(ReadOnlyMemory<>) || type.GetGenericTypeDefinition() == typeof(Memory<>)))
        {
            if (KeyReaderOf(type.GetGenericArguments()[0]) is not { } item)
            {
                return null;
            }

            var toArray = type.GetMethod(nameof(ReadOnlyMemory<>.ToArray), Type.EmptyTypes)!;
            return (value, keys) => ReadAll((IEnumerable)toArray.Invoke(value, null)!, item, keys);
        }

        var itemType = type.IsArray
            ? type.GetElementType()
            : type.GetInterfaces().Append(type)
                .FirstOrDefault(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments()[0];

        if (itemType is not null)
        {
            return KeyReaderOf(itemType) is { } item ? (value, keys) => ReadAll((IEnumerable)value, item, keys) : null;
        }

        // A value with keys inside: a stream position, a pair of a key and a value, the parameters of a script.
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.PropertyType == typeof(RedisKey) && property.GetIndexParameters().Length == 0 && property.CanRead)
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToArray();
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(field => field.FieldType == typeof(RedisKey))
            .OrderBy(field => field.Name, StringComparer.Ordinal)
            .ToArray();

        if (properties.Length == 0 && fields.Length == 0)
        {
            return null;
        }

        // A value that is a key or a plain value says which one it is.
        var isKey = type.GetProperty("IsKey", BindingFlags.Public | BindingFlags.Instance) is { CanRead: true } flag && flag.PropertyType == typeof(bool)
            ? flag
            : null;

        return (value, keys) =>
        {
            if (isKey is not null && !(bool)isKey.GetValue(value)!)
            {
                return;
            }

            foreach (var property in properties)
            {
                keys.Add((string?)(RedisKey)property.GetValue(value)! ?? "");
            }

            foreach (var field in fields)
            {
                keys.Add((string?)(RedisKey)field.GetValue(value)! ?? "");
            }
        };
    }

    private static void ReadAll(IEnumerable values, KeyReader item, List<string> keys)
    {
        foreach (var value in values)
        {
            if (value is not null)
            {
                item(value, keys);
            }
        }
    }
}
