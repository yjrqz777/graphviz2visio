using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Graphviz2Visio.Core.Models
{
    public sealed class PageLinkManifest
    {
        [JsonPropertyName("links")]
        public List<PageLinkSpec> Links { get; set; } = new List<PageLinkSpec>();

        [JsonPropertyName("parents")]
        public Dictionary<string, string> Parents { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        public static PageLinkManifest LoadFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new PageLinkManifest();
            if (!File.Exists(path))
                throw new FileNotFoundException("找不到跳转配置文件", path);

            string json = File.ReadAllText(path);
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };

            PageLinkManifest manifest = JsonSerializer.Deserialize<PageLinkManifest>(json, options)
                ?? new PageLinkManifest();
            manifest.Links ??= new List<PageLinkSpec>();
            manifest.Parents ??= new Dictionary<string, string>(StringComparer.Ordinal);
            return manifest;
        }
    }

    public sealed class PageLinkSpec
    {
        [JsonPropertyName("fromPage")]
        public string FromPage { get; set; }

        [JsonPropertyName("nodeId")]
        public string NodeId { get; set; }

        [JsonPropertyName("labelContains")]
        public string LabelContains { get; set; }

        [JsonPropertyName("targetPage")]
        public string TargetPage { get; set; }

        [JsonPropertyName("description")]
        public string Description { get; set; }
    }
}
