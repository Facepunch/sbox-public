namespace Sandbox;

/// <summary>
/// The textures a <see cref="BakedLightmap"/> bake lights an object from.
/// </summary>
/// <param name="Indices">The bake index of the static light in each of a luxel's four channels.</param>
/// <param name="Strengths">How much of each of those lights reaches the luxel, square rooted.</param>
/// <param name="Irradiance">Indirect light at each luxel.</param>
/// <param name="Direction">Where that light comes from in the surface's tangent space, how much of it is ambient, and baked occlusion.</param>
public sealed record LightmapTextures( Texture Indices, Texture Strengths, Texture Irradiance, Texture Direction )
{
	/// <summary>Scale from the mesh's coordinates to normalized UVs. Omit for coordinates in luxels.</summary>
	[System.Text.Json.Serialization.JsonIgnore( Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull )]
	public Vector2? UvScale { get; init; }
}

public partial class SceneObject
{
	/// <summary>
	/// The bake this object is lit from (<see cref="SetLightmap"/>), or null. Every draw of a lightmapped object reads its
	/// lightmaps, and it isn't lit from a probe volume. Its world's renderer makes the lightmap attributes its draws read
	/// (the textures, <c>BakedLightingConstantBuffer_t</c> and <c>D_BAKED_LIGHTING_FROM_LIGHTMAP</c>), one set per bake.
	/// </summary>
	internal LightmapTextures Lightmap { get; private set; }

	/// <summary>
	/// Light this object from lightmaps, as <c>RenderTools::SetSceneObjectLightmapAttributes</c> lights a map's. Its
	/// mesh needs lightmap coordinates in luxels. Pass nothing to light it normally again.
	/// </summary>
	internal void SetLightmap( LightmapTextures lightmap = null )
	{
		var lit = lightmap is not null && Valid( lightmap.Indices ) && Valid( lightmap.Strengths ) && Valid( lightmap.Irradiance ) && Valid( lightmap.Direction );
		if ( !lit ) lightmap = null;
		if ( Lightmap == lightmap ) return;

		var was = Lightmap;
		Lightmap = lightmap;

		// A probe volume around it would light it instead; unlit again, its materials decide that once more
		if ( lightmap is not null ) Flags.SetFlag( Rendering.SceneObjectFlags.NeedsLightProbe, false );
		else UpdateFlagsBasedOnMaterial();

		// Its draws all read the lightmaps, or none do: they're worked out again
		if ( (was is null) != (lightmap is null) ) NotifyChanged( Rendering.SceneObjectChange.Model );
		else NotifyChanged( Rendering.SceneObjectChange.Settings );
	}

	static bool Valid( Texture texture ) => texture.IsValid() && !texture.IsError;
}
