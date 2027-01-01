namespace Editor.TerrainEditor;

/// <summary>
/// Flatten an area of terrain, to where the stroke starts or to a height you set.<br/> <br/>
/// <b>Ctrl</b> - set the height to the ground's
/// </summary>
[Title( "Flatten" )]
[Icon( "trending_flat" )]
[Alias( "tools.terrain.flatten" )]
[Group( "1" )]
[Order( 0 )]
public class FlattenTool : BaseBrushTool
{
	/// <summary>
	/// Align the flatten plane to the terrain surface normal where the stroke starts,
	/// instead of the world up axis - lets you flatten along slopes.
	/// </summary>
	[Property, Title( "Align to Surface" ), HideIf( nameof( UseHeight ), true )]
	public bool AlignToSurface
	{
		get => _alignToSurface;
		set
		{
			_alignToSurface = value;
			EditorCookie.Set( "TerrainTool.FlattenAlignToSurface", value );
		}
	}
	bool _alignToSurface = EditorCookie.Get( "TerrainTool.FlattenAlignToSurface", false );

	/// <summary>
	/// Flatten to a height you set, instead of the height where the stroke starts.
	/// </summary>
	[Property, Title( "Set Height" )] public bool UseHeight { get; set; }

	/// <summary>
	/// The height to flatten to, above the terrain's lowest. Ctrl+click the ground to use its height.
	/// </summary>
	[Property, ShowIf( nameof( UseHeight ), true )] public float Height { get; set; } = 2000;

	public override string CtrlAction => UseHeight ? "Pick a height" : null;

	Vector3 _surfaceNormal = Vector3.Up;
	Vector3 _point;
	Vector3 _normal;
	bool _picking;

	public FlattenTool( TerrainEditorTool terrainEditorTool ) : base( terrainEditorTool )
	{
		Mode = SculptMode.Flatten;
	}

	protected override Plane CreateStrokePlane( Terrain terrain, Vector3 hitWorldPos )
	{
		if ( AlignToSurface )
			return new Plane( hitWorldPos, _surfaceNormal );

		return base.CreateStrokePlane( terrain, hitWorldPos );
	}

	public override bool GetHitPosition( Terrain terrain, out Vector3 position )
	{
		if ( UseHeight ) return base.GetHitPosition( terrain, out position );
		if ( _dragging ) return GetPlanePosition( terrain, out position );

		if ( AlignToSurface )
		{
			if ( terrain.RayIntersects( Gizmo.CurrentRay, Gizmo.RayDepth, out position, out var localNormal ) )
			{
				_surfaceNormal = terrain.WorldTransform.NormalToWorld( localNormal );
				return true;
			}

			_surfaceNormal = terrain.WorldTransform.Rotation.Up;
		}

		return base.GetHitPosition( terrain, out position );
	}

	protected override void StrokeStarted( Terrain terrain, Vector3 position )
	{
		_picking = UseHeight && Gizmo.IsCtrlPressed;
		if ( _picking )
		{
			Height = MathF.Round( position.z );
			return;
		}

		_point = UseHeight ? position.WithZ( Height ) : position;
		_normal = UseHeight ? Vector3.Up : terrain.WorldTransform.NormalToLocal( StrokePlane.Normal );
		base.StrokeStarted( terrain, position );
	}

	protected override void StrokeMoved( Terrain terrain, Vector3 position )
	{
		if ( _picking ) Height = MathF.Round( position.z );
		else base.StrokeMoved( terrain, position );
	}

	protected override RectInt Apply( Terrain terrain, ReadOnlySpan<TerrainDab> dabs ) => Brush.Flatten( terrain, _point, _normal, dabs );

	public override (string Title, string Description, Action<Terrain> Run)? WholeTerrain => !UseHeight ? null
		: ("Fill Terrain", "Set the whole terrain to this height.", terrain => EditWhole( terrain, () => Brush.Flatten( terrain, new Vector3( 0, 0, Height ), Vector3.Up, default ) ));

	protected override void DrawToolPreview( Terrain terrain, Vector3 worldHitPos )
	{
		if ( UseHeight )
		{
			var ground = terrain.WorldTransform.PointToLocal( worldHitPos );
			worldHitPos = terrain.WorldTransform.PointToWorld( ground.WithZ( Height ) );
		}

		var normal = UseHeight ? terrain.WorldTransform.Rotation.Up
			: _dragging ? StrokePlane.Normal
			: AlignToSurface ? _surfaceNormal
			: terrain.WorldTransform.Rotation.Up;
		var color = Color.FromBytes( 150, 150, 250 ).WithAlpha( _dragging ? 0.6f : 0.35f );
		var size = _parent.BrushSettings.Size;

		using ( Gizmo.Scope( "FlattenPlanePreview", worldHitPos, Rotation.LookAt( normal ) ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.LineThickness = 2;

			// Rings extending past the brush so the flatten plane reads against the terrain
			for ( int i = 1; i <= 3; i++ )
			{
				Gizmo.Draw.Color = color.WithAlphaMultiplied( 1.0f / i );
				Gizmo.Draw.LineCircle( Vector3.Zero, size * (1.0f + i * 0.25f), sections: 48 );
			}

			var extent = size * 1.75f;
			Gizmo.Draw.Color = color;
			Gizmo.Draw.Line( Vector3.Left * extent, Vector3.Right * extent );
			Gizmo.Draw.Line( Vector3.Up * extent, Vector3.Down * extent );

			// Plane normal
			Gizmo.Draw.Color = color.WithAlpha( 1.0f );
			Gizmo.Draw.Arrow( Vector3.Zero, Vector3.Forward * size * 0.5f );
		}
	}
}
