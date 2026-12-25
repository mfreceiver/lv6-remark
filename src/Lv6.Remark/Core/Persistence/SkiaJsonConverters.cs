#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using SkiaSharp;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lv6.Remark.Core.Persistence;

internal sealed class SKPointJsonConverter : JsonConverter<SKPoint>
{
    public override SKPoint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        float? x = null;
        float? y = null;

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected SKPoint object."); // i18n-ignore: 内部 JSON 反序列化异常
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (x is null || y is null)
                    throw new JsonException("标注坐标字段不完整。");
                return new SKPoint(x.Value, y.Value);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected SKPoint property."); // i18n-ignore: 内部 JSON 反序列化异常
            }

            string? propertyName = reader.GetString();
            reader.Read();

            if (string.Equals(propertyName, "x", StringComparison.OrdinalIgnoreCase))
            {
                x = SkiaJsonNumber.Read(ref reader, x);
            }
            else if (string.Equals(propertyName, "y", StringComparison.OrdinalIgnoreCase))
            {
                y = SkiaJsonNumber.Read(ref reader, y);
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Incomplete SKPoint object."); // i18n-ignore: 内部 JSON 反序列化异常
    }

    public override void Write(Utf8JsonWriter writer, SKPoint value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("x", value.X);
        writer.WriteNumber("y", value.Y);
        writer.WriteEndObject();
    }
}

internal sealed class SKSizeJsonConverter : JsonConverter<SKSize>
{
    public override SKSize Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        float? width = null;
        float? height = null;

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected SKSize object."); // i18n-ignore: 内部 JSON 反序列化异常
        }

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (width is null || height is null)
                    throw new JsonException("标注尺寸字段不完整。");
                return new SKSize(width.Value, height.Value);
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected SKSize property."); // i18n-ignore: 内部 JSON 反序列化异常
            }

            string? propertyName = reader.GetString();
            reader.Read();

            if (string.Equals(propertyName, "width", StringComparison.OrdinalIgnoreCase))
            {
                width = SkiaJsonNumber.Read(ref reader, width);
            }
            else if (string.Equals(propertyName, "height", StringComparison.OrdinalIgnoreCase))
            {
                height = SkiaJsonNumber.Read(ref reader, height);
            }
            else
            {
                reader.Skip();
            }
        }

        throw new JsonException("Incomplete SKSize object."); // i18n-ignore: 内部 JSON 反序列化异常
    }

    public override void Write(Utf8JsonWriter writer, SKSize value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("width", value.Width);
        writer.WriteNumber("height", value.Height);
        writer.WriteEndObject();
    }
}

internal static class SkiaJsonNumber
{
    internal static float Read(ref Utf8JsonReader reader, float? previous)
    {
        if (previous.HasValue || reader.TokenType != JsonTokenType.Number ||
            !reader.TryGetSingle(out float value) || !float.IsFinite(value))
            throw new JsonException("标注坐标或尺寸无效。");

        return value;
    }
}
