using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace Zwcad.ControlMcp.Plugin;

/// <summary>
/// Serializes arbitrary script return values to plain JSON. Primitive values,
/// collections, dictionaries and anonymous/POCO objects become standard JSON;
/// CAD runtime objects (DBObject, ObjectId, Handle, ...) fall back to
/// { "kind": "runtime_value", "type": "...", "string": "..." }.
/// </summary>
internal static class RuntimeJsonWriter
{
    private const int MaxDepth = 16;
    private const int MaxCollectionItems = 5000;

    public static string Serialize(object? value)
    {
        var builder = new StringBuilder(128);
        var visited = new HashSet<object>(ReferenceComparer.Instance);
        WriteValue(builder, value, 0, visited);
        return builder.ToString();
    }

    private static void WriteValue(
        StringBuilder builder,
        object? value,
        int depth,
        HashSet<object> visited)
    {
        if (value == null)
        {
            builder.Append("null");
            return;
        }

        if (value is string text)
        {
            WriteString(builder, text);
            return;
        }

        if (value is char character)
        {
            WriteString(builder, character.ToString());
            return;
        }

        if (value is bool boolean)
        {
            builder.Append(boolean ? "true" : "false");
            return;
        }

        if (value is byte[] bytes)
        {
            WriteString(builder, Convert.ToBase64String(bytes));
            return;
        }

        if (value is sbyte || value is byte || value is short || value is ushort ||
            value is int || value is uint || value is long || value is ulong ||
            value is float || value is double || value is decimal)
        {
            WriteNumber(builder, value);
            return;
        }

        if (value is Enum enumValue)
        {
            WriteString(builder, enumValue.ToString());
            return;
        }

        if (value is DateTime dateTime)
        {
            WriteString(builder, dateTime.ToString("O", CultureInfo.InvariantCulture));
            return;
        }

        if (value is DateTimeOffset dateTimeOffset)
        {
            WriteString(builder, dateTimeOffset.ToString("O", CultureInfo.InvariantCulture));
            return;
        }

        if (value is Guid guid)
        {
            WriteString(builder, guid.ToString("D"));
            return;
        }

        if (value is TimeSpan timeSpan)
        {
            WriteString(builder, timeSpan.ToString());
            return;
        }

        if (value is Type typeValue)
        {
            WriteString(builder, typeValue.FullName ?? typeValue.Name);
            return;
        }

        if (depth >= MaxDepth)
        {
            WriteDegraded(builder, value, "max_depth_exceeded");
            return;
        }

        var type = value.GetType();
        if (IsCadRuntimeObject(type))
        {
            WriteDegraded(builder, value, null);
            return;
        }

        var trackReference = !type.IsValueType;
        if (trackReference && !visited.Add(value))
        {
            WriteString(builder, "<circular:" + (type.FullName ?? type.Name) + ">");
            return;
        }

        try
        {
            if (value is IDictionary dictionary)
            {
                WriteDictionary(builder, dictionary, depth, visited);
                return;
            }

            if (value is IEnumerable enumerable)
            {
                WriteArray(builder, enumerable, depth, visited);
                return;
            }

            WriteObject(builder, value, type, depth, visited);
        }
        finally
        {
            if (trackReference)
            {
                visited.Remove(value);
            }
        }
    }

    private static void WriteDictionary(
        StringBuilder builder,
        IDictionary dictionary,
        int depth,
        HashSet<object> visited)
    {
        builder.Append('{');
        var first = true;
        var count = 0;
        foreach (DictionaryEntry entry in dictionary)
        {
            if (count++ >= MaxCollectionItems)
            {
                break;
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            var key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
            WriteString(builder, key);
            builder.Append(':');
            WriteValue(builder, entry.Value, depth + 1, visited);
        }

        builder.Append('}');
    }

    private static void WriteArray(
        StringBuilder builder,
        IEnumerable enumerable,
        int depth,
        HashSet<object> visited)
    {
        builder.Append('[');
        var first = true;
        var count = 0;
        foreach (var item in enumerable)
        {
            if (count++ >= MaxCollectionItems)
            {
                builder.Append(first ? string.Empty : ",");
                WriteString(builder, "... truncated after " + MaxCollectionItems + " items");
                break;
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            WriteValue(builder, item, depth + 1, visited);
        }

        builder.Append(']');
    }

    private static void WriteObject(
        StringBuilder builder,
        object value,
        Type type,
        int depth,
        HashSet<object> visited)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);
        if (properties.Length == 0 && fields.Length == 0)
        {
            WriteDegraded(builder, value, "opaque_value");
            return;
        }

        builder.Append('{');
        var first = true;
        foreach (var property in properties)
        {
            if (!property.CanRead ||
                property.GetIndexParameters().Length != 0 ||
                property.GetMethod == null ||
                !property.GetMethod.IsPublic)
            {
                continue;
            }

            object? propertyValue;
            try
            {
                propertyValue = property.GetValue(value, null);
            }
            catch
            {
                continue;
            }

            AppendMember(builder, ref first, property.Name, propertyValue, depth, visited);
        }

        foreach (var field in fields)
        {
            object? fieldValue;
            try
            {
                fieldValue = field.GetValue(value);
            }
            catch
            {
                continue;
            }

            AppendMember(builder, ref first, field.Name, fieldValue, depth, visited);
        }

        builder.Append('}');
    }

    private static void AppendMember(
        StringBuilder builder,
        ref bool first,
        string name,
        object? memberValue,
        int depth,
        HashSet<object> visited)
    {
        if (!first)
        {
            builder.Append(',');
        }

        first = false;
        WriteString(builder, name);
        builder.Append(':');
        WriteValue(builder, memberValue, depth + 1, visited);
    }

    private static bool IsCadRuntimeObject(Type type)
    {
        var ns = type.Namespace ?? string.Empty;
        if (!ns.StartsWith("ZwSoft.ZwCAD", StringComparison.Ordinal))
        {
            return false;
        }

        if (type.IsEnum)
        {
            return false;
        }

        // Plain geometry / color structs serialize cleanly through reflection.
        if (ns == "ZwSoft.ZwCAD.Geometry" || ns == "ZwSoft.ZwCAD.Colors")
        {
            return false;
        }

        return true;
    }

    private static void WriteDegraded(StringBuilder builder, object value, string? reason)
    {
        var type = value.GetType();
        string text;
        try
        {
            text = value.ToString() ?? string.Empty;
        }
        catch
        {
            text = string.Empty;
        }

        builder.Append("{\"kind\":\"runtime_value\",\"type\":");
        WriteString(builder, type.FullName ?? type.Name);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            builder.Append(",\"reason\":");
            WriteString(builder, reason!);
        }

        builder.Append(",\"string\":");
        WriteString(builder, text);
        builder.Append('}');
    }

    private static void WriteNumber(StringBuilder builder, object value)
    {
        switch (value)
        {
            case float floatValue:
                if (float.IsNaN(floatValue) || float.IsInfinity(floatValue))
                {
                    WriteString(builder, floatValue.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    builder.Append(floatValue.ToString("R", CultureInfo.InvariantCulture));
                }

                return;
            case double doubleValue:
                if (double.IsNaN(doubleValue) || double.IsInfinity(doubleValue))
                {
                    WriteString(builder, doubleValue.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    builder.Append(doubleValue.ToString("G17", CultureInfo.InvariantCulture));
                }

                return;
            case decimal decimalValue:
                builder.Append(decimalValue.ToString(CultureInfo.InvariantCulture));
                return;
            default:
                builder.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
        }
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < 0x20 || character == '\u2028' || character == '\u2029')
                    {
                        builder.Append("\\u");
                        builder.Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
    }

    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static ReferenceComparer Instance { get; } = new ReferenceComparer();

        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

        public int GetHashCode(object obj) =>
            System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}