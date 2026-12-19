using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;

namespace Zwcad.ControlMcp.Plugin.Tools;

internal sealed class ToolException : Exception
{
    public ToolException(string status, string message)
        : base(message)
    {
        Status = status;
    }

    public string Status { get; }
}

/// <summary>
/// Small dynamic-JSON argument wrapper on top of JavaScriptSerializer so the
/// .NET 4.8 plugin can consume arbitrary tool argument objects.
/// </summary>
internal sealed class JsonArgs
{
    private readonly Dictionary<string, object?> _values;

    private JsonArgs(Dictionary<string, object?> values)
    {
        _values = values;
    }

    public static JsonArgs Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new JsonArgs(
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));
        }

        var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        var raw = serializer.DeserializeObject(json!) as IDictionary;
        return raw == null
            ? new JsonArgs(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase))
            : new JsonArgs(ToDictionary(raw));
    }

    public static JsonArgs FromDictionary(IDictionary? dictionary) =>
        new JsonArgs(dictionary == null
            ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            : ToDictionary(dictionary));

    private static Dictionary<string, object?> ToDictionary(IDictionary source)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in source)
        {
            result[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] =
                entry.Value;
        }

        return result;
    }

    public bool Has(string key) =>
        _values.TryGetValue(key, out var value) && value != null;

    public object? Raw(string key) =>
        _values.TryGetValue(key, out var value) ? value : null;

    public string? GetString(string key, string? defaultValue = null)
    {
        var value = Raw(key);
        return value == null
            ? defaultValue
            : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    public string RequireString(string key)
    {
        var value = GetString(key);
        return string.IsNullOrWhiteSpace(value)
            ? throw new ToolException("invalid_arguments", $"'{key}' is required.")
            : value!;
    }

    public bool GetBool(string key, bool defaultValue = false)
    {
        var value = Raw(key);
        if (value == null)
        {
            return defaultValue;
        }

        if (value is bool boolean)
        {
            return boolean;
        }

        return bool.TryParse(
                   Convert.ToString(value, CultureInfo.InvariantCulture),
                   out var parsed)
               && parsed;
    }

    public double GetDouble(string key, double defaultValue = 0) =>
        ToDouble(Raw(key), defaultValue);

    public double? GetNullableDouble(string key)
    {
        var value = Raw(key);
        return value == null ? (double?)null : ToDouble(value, 0);
    }

    public int GetInt(string key, int defaultValue = 0)
    {
        var value = Raw(key);
        return value == null
            ? defaultValue
            : (int)Math.Round(ToDouble(value, defaultValue));
    }

    public JsonArgs? GetObject(string key)
    {
        var value = Raw(key);
        return value is IDictionary dictionary ? FromDictionary(dictionary) : null;
    }

    public List<JsonArgs> GetObjectList(string key)
    {
        var result = new List<JsonArgs>();
        var value = Raw(key);
        if (value is IEnumerable enumerable && !(value is string))
        {
            foreach (var item in enumerable)
            {
                if (item is IDictionary dictionary)
                {
                    result.Add(FromDictionary(dictionary));
                }
            }
        }

        return result;
    }

    public List<string> GetStringList(string key)
    {
        var result = new List<string>();
        var value = Raw(key);
        if (value == null)
        {
            return result;
        }

        if (value is string single)
        {
            result.Add(single);
            return result;
        }

        if (value is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                if (item != null)
                {
                    result.Add(Convert.ToString(item, CultureInfo.InvariantCulture) ?? string.Empty);
                }
            }
        }

        return result;
    }

    public List<double> GetDoubleList(string key)
    {
        var result = new List<double>();
        var value = Raw(key);
        if (value is IEnumerable enumerable && !(value is string))
        {
            foreach (var item in enumerable)
            {
                result.Add(ToDouble(item, 0));
            }
        }

        return result;
    }

    public List<double[]> GetPointList(string key)
    {
        var result = new List<double[]>();
        var value = Raw(key);
        if (value is IEnumerable enumerable && !(value is string))
        {
            foreach (var item in enumerable)
            {
                if (item is IEnumerable pointValues && !(item is string))
                {
                    var point = new List<double>();
                    foreach (var coordinate in pointValues)
                    {
                        point.Add(ToDouble(coordinate, 0));
                    }

                    result.Add(point.ToArray());
                }
            }
        }

        return result;
    }

    public double[]? GetPoint(string key)
    {
        var value = Raw(key);
        if (!(value is IEnumerable enumerable) || value is string)
        {
            return null;
        }

        var coordinates = new List<double>();
        foreach (var coordinate in enumerable)
        {
            coordinates.Add(ToDouble(coordinate, 0));
        }

        return coordinates.ToArray();
    }

    public double[] RequirePoint(string key)
    {
        var point = GetPoint(key);
        if (point == null || point.Length < 2)
        {
            throw new ToolException(
                "invalid_arguments",
                $"'{key}' must be a coordinate array such as [x, y].");
        }

        return point;
    }

    public Dictionary<string, object?>? GetStringMap(string key)
    {
        var value = Raw(key);
        if (!(value is IDictionary dictionary))
        {
            return null;
        }

        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in dictionary)
        {
            result[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] =
                entry.Value;
        }

        return result;
    }

    public static double ToDouble(object? value, double defaultValue = 0)
    {
        switch (value)
        {
            case null:
                return defaultValue;
            case double doubleValue:
                return doubleValue;
            case int intValue:
                return intValue;
            case long longValue:
                return longValue;
            case float floatValue:
                return floatValue;
            case decimal decimalValue:
                return (double)decimalValue;
            default:
                return double.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture,
                    out var parsed)
                    ? parsed
                    : defaultValue;
        }
    }
}