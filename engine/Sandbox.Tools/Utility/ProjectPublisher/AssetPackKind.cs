namespace Editor;

/// <summary>
/// Distinguishes between project asset packs and editor code/tool packs.
/// </summary>
public enum AssetPackKind
{
	/// <summary>
	/// Authoring files rooted under the project's Assets directory.
	/// </summary>
	AssetPack,

	/// <summary>
	/// Editor code and tools rooted under the project's Editor directory.
	/// </summary>
	EditorPack
}

internal static class AssetPackKindExtensions
{
	internal static string Tag( this AssetPackKind kind )
		=> kind == AssetPackKind.EditorPack ? "editorpack" : "assetpack";

	internal static string RootFolder( this AssetPackKind kind )
		=> kind == AssetPackKind.EditorPack ? "Editor" : "Assets";

	internal static string ManifestName( this AssetPackKind kind )
		=> kind == AssetPackKind.EditorPack ? "editorpack.json" : "assetpack.json";

	internal static string StagePrefix( this AssetPackKind kind )
		=> kind == AssetPackKind.EditorPack ? ".editorpack-" : ".assetpack-";
}
