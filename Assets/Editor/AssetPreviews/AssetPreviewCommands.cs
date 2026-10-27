using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Unity.Pipeline.Commands;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace JpPipelineTest.AssetPreviews
{
    /// <summary>
    /// Renders asset thumbnails for the UP Dashboard's asset grid — the same previews the
    /// Project window shows.
    ///
    ///   asset_preview   render one asset's preview to Library/AssetPreviews/&lt;key&gt;.png
    ///
    /// The dashboard's dev server picks the key (asset GUID plus a version stamp), serves
    /// the PNG from disk afterwards, and only asks the Editor again when the key changes.
    /// </summary>
    static class AssetPreviewCommands
    {
        static readonly Regex s_Key = new("^[a-f0-9]{32}-[0-9]+$");

        static string PreviewDirectory => Path.GetFullPath("Library/AssetPreviews");

        [CliCommand("asset_preview", "Render an asset's preview to Library/AssetPreviews/<key>.png and return its path. Fails for assets without a preview (scenes, scripts, settings).",
            Tags = new[] { "assets" })]
        static async Task<object> Preview(
            [CliArg("guid", "Asset GUID, as in its .meta file")] string guid,
            [CliArg("key", "Cache file name: <guid>-<version>")] string key)
        {
            if (!s_Key.IsMatch(key) || !key.StartsWith(guid))
                throw new ArgumentException($"Invalid preview key '{key}'");

            var path = Path.Combine(PreviewDirectory, key + ".png");
            if (File.Exists(path)) return new { path, cached = true };

            var asset = AssetDatabase.LoadMainAssetAtPath(AssetDatabase.GUIDToAssetPath(guid));
            if (asset == null) throw new ArgumentException($"No asset with GUID {guid}");

            var texture = await Render(asset);
            if (texture == null) throw new InvalidOperationException($"{asset.name} has no preview");

            Directory.CreateDirectory(PreviewDirectory);
            File.WriteAllBytes(path, Readable(texture).EncodeToPNG());
            return new { path, cached = false };
        }

        /// <summary>Previews render over several Editor frames; wait up to ~5 s for one.</summary>
        static async Task<Texture2D> Render(Object asset)
        {
            for (var i = 0; i < 100; i++)
            {
                var preview = AssetPreview.GetAssetPreview(asset);
                if (preview != null) return preview;
                if (!AssetPreview.IsLoadingAssetPreview(asset.GetEntityId())) return null;
                await Task.Delay(50);
            }
            return null;
        }

        /// <summary>Preview textures may not be CPU-readable, so copy through a RenderTexture.</summary>
        static Texture2D Readable(Texture2D source)
        {
            var rt = RenderTexture.GetTemporary(source.width, source.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var previous = RenderTexture.active;
            try
            {
                Graphics.Blit(source, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(source.width, source.height, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0);
                copy.Apply();
                return copy;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
            }
        }
    }
}
