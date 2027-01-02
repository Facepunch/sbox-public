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

/// <summary>
/// Previews a material dragged over the scene on what's under the cursor, and puts back what was there.
/// </summary>
public sealed class MaterialDropPreview
{
	Component component;
	Material original;
	int triangle;

	/// <summary>
	/// Move the preview to what the trace hit, restoring what it was on before. Without a material it's only restored.
	/// </summary>
	public void Update( in SceneTraceResult trace, Material material )
	{
		Restore();

		if ( material is null || !trace.GameObject.IsValid() ) return;
		if ( trace.GameObject.Components.Get<Component.IMaterialSetter>() is not { } setter ) return;

		triangle = trace.Triangle;
		// A model renderer's SetMaterial sets its override for every triangle, so the preview puts the override back,
		// not the hovered triangle's own material
		original = setter is ModelRenderer renderer ? renderer.MaterialOverride : setter.GetMaterial( triangle );
		component = (Component)setter;

		setter.SetMaterial( material, triangle );
	}

	/// <summary>
	/// Put back the material from before the preview, if there is one.
	/// </summary>
	public void Restore()
	{
		if ( component.IsValid() )
			((Component.IMaterialSetter)component).SetMaterial( original, triangle );

		component = null;
		original = null;
	}
}
