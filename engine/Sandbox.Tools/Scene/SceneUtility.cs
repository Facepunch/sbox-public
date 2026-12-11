using System.Text.Json.Nodes;

namespace Editor;

public static class SceneEditor
{
	/// <summary>
	/// Trace finite water surfaces in the scene for editor viewport picking.
	/// </summary>
	public static bool TryTraceWaterBody( Scene scene, Ray ray, float maxDistance, out WaterBody hit, out float distance, out BBox localBounds )
	{
		if ( WaterBody.TryTraceEditorSurface( scene, ray, maxDistance, out hit, out distance ) )
		{
			localBounds = hit.EditorLocalBounds;
			return true;
		}

		localBounds = default;
		return false;
	}

	/// <summary>
	/// Is there a <see cref="Component"/> type in the clipboard?
	/// </summary>
	public static bool HasComponentInClipboard()
	{
		return IsComponentJson( EditorUtility.Clipboard.Paste() );
	}

	/// <summary>
	/// Does this text look like a serialized <see cref="Component"/> - a json object
	/// whose __type is a known component type?
	/// </summary>
	internal static bool IsComponentJson( string text )
	{
		try
		{
			if ( JsonNode.Parse( text ) is JsonObject jso )
			{
				var componentType = TypeLibrary.GetType<Component>( (string)jso["__type"] );
				return componentType is not null;
			}
		}
		catch
		{
			// Do nothing.
		}

		return false;
	}
}
