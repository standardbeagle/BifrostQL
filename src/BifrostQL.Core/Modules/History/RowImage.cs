using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace BifrostQL.Core.Modules.History
{
    /// <summary>A row as a history entry or an undo record stores it: one JSON object of column names and values.</summary>
    internal static class RowImage
    {
        /// <summary>
        /// Whether <paramref name="image"/> holds a value of one of <paramref name="columns"/>. Null and empty
        /// text are none, nor are blanks alone: a fixed-length column pads empty text with them. An image
        /// that is no JSON object may hold one unseen, so it counts.
        /// </summary>
        internal static bool HoldsAny(string image, IReadOnlySet<string> columns)
        {
            try
            {
                using var document = JsonDocument.Parse(image);
                return document.RootElement.ValueKind switch
                {
                    JsonValueKind.Null => false,
                    JsonValueKind.Object => document.RootElement.EnumerateObject().Any(p => columns.Contains(p.Name) && IsValue(p.Value)),
                    _ => true,
                };
            }
            catch (JsonException)
            {
                return true;
            }

            static bool IsValue(JsonElement value) => value.ValueKind switch
            {
                JsonValueKind.Null => false,
                JsonValueKind.String => value.GetString()!.AsSpan().TrimEnd(' ').Length > 0,
                _ => true,
            };
        }

        /// <summary>
        /// <paramref name="image"/> without <paramref name="columns"/>, or null when it has none of them.
        /// Throws <see cref="JsonException"/> for an image that is no JSON object.
        /// </summary>
        internal static string? Without(string image, IReadOnlySet<string> columns)
        {
            using var document = JsonDocument.Parse(image);
            // The writer stores a null image as SQL NULL; a JSON null holds nothing either.
            if (document.RootElement.ValueKind == JsonValueKind.Null)
                return null;
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new JsonException("A row image is a JSON object.");
            if (!document.RootElement.EnumerateObject().Any(p => columns.Contains(p.Name)))
                return null;
            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                foreach (var property in document.RootElement.EnumerateObject())
                    if (!columns.Contains(property.Name))
                        property.WriteTo(json);
                json.WriteEndObject();
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
}
