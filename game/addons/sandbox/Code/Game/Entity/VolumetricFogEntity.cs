[Title( "#asset.volumetricfog.title" )]
[Icon( "foggy" )]
public sealed class VolumetricFogEntity : Component
{
	[Property, Title( "#entity.property.color" ), Description( "#entity.description.fog_color" ), ClientEditable, Group( "#entity.group.fog" ), Order( 0 )]
	public Color Color { get; set { field = value; UpdateFog(); } } = Color.White;

	/// <summary>
	/// How visible this fog is
	/// </summary>
	[Property, Title( "#entity.property.fog_strength" ), Description( "#entity.description.fog_strength" ), Range( 0, 1 ), Step( 0.01f ), ClientEditable, Group( "#entity.group.fog" ), Order( 1 )]
	public float Strength { get; set { field = value; UpdateFog(); } } = 1;

	/// <summary>
	/// How much area volumetric fog covers
	/// </summary>
	[Property, Title( "#entity.property.fog_bounds" ), Description( "#entity.description.fog_bounds" ), ClientEditable, Group( "#entity.group.fog" ), Order( 2 )]
	public Vector3 Bounds { get; set { field = value; UpdateFog(); } } = 30000;

	protected override void OnEnabled() => UpdateFog();

	void UpdateFog()
	{
		if ( GetComponent<VolumetricFogVolume>( true ) is not { } fog )
			return;

		fog.Color = Color;
		fog.Strength = Strength;
		fog.Bounds = BBox.FromPositionAndSize( 0, Bounds.Abs() );
	}
}
