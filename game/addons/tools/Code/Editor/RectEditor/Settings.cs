using System.Text.Json.Serialization;

namespace Editor.RectEditor;

public class Settings
{
	// Rect Editor Settings
	[Hide] public string ReferenceMaterial { get; set; } = null;
	[Hide] public bool ShowNormalizedValues { get; set; } = false;
	public int GridSize { get; set => field = Math.Clamp( value, 1, RectAssetData.Resolution ); } = 16;

	// Fast Texture Tool Settings
	[Hide, JsonIgnore] public bool IsFastTextureTool { get; set; }

	[JsonIgnore, ShowIf( nameof( IsFastTextureTool ), true ), InlineEditor, WideMode]
	public FastTextureSettings FastTextureSettings { get; set; } = new();
}
