using Sandbox.Rendering;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>
/// The Decal component projects textures onto model's opaque or transparent surfaces.
/// They inherit and modify the PBR properties of the surface they're projected on.
/// </summary>
[Expose]
[Title( "Decal" )]
[Category( "Rendering" )]
[Icon( "lens_blur" )]
[EditorHandle( "materials/gizmo/decal.png" )]
[HelpUrl( "https://sbox.game/dev/doc/scene/components/reference/decals/" )]
public sealed partial class Decal : Component, Component.ExecuteInEditor, Component.ITemporaryEffect
{
	[Property, WideMode]
	public List<DecalDefinition> Decals { get; set { field = value; _inputVersion++; } } = [];

	[Obsolete] public Texture ColorTexture { get; set; }
	[Obsolete] public Texture NormalTexture { get; set; }
	[Obsolete] public Texture RMOTexture { get; set; }

	double _startTime;
	DecalSceneObject _sceneObject;
	private uint _sequenceId = 0;
	int _seed = 0;
	DecalDefinition _def;
	bool _isActive;

	// Bumped by the properties and the transform: what a static decal's per frame update reads that can change
	int _inputVersion;
	StaticInputs? _static;

	/// <summary>
	/// How long should this decal live for?
	/// </summary>
	[Property, Header( "Life" )]
	public ParticleFloat LifeTime { get; set { field = value; _inputVersion++; } } = 0;

	/// <summary>
	/// If true then the decal will repeat itself forever
	/// </summary>
	[Property]
	public bool Looped { get; set; }

	/// <summary>
	/// If true then this decal will automatically get removed when maxdecals are exceeded. This is good for
	/// things like bullect impacts, where you want to keep them around for as long as possible but also
	/// don't want to have an unlimited amount of them hanging around.
	/// 
	/// Note that while the component will be destroyed, you probably want a TemporaryEffect component on the 
	/// GameObject to make sure it all gets fully deleted.
	/// </summary>
	[Property]
	public bool Transient
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( _sceneObject is null ) return;
			if ( value ) RegisterTransient();
			else UnregisterTransient();
		}
	}

	/// <summary>
	/// A 2D size of the decal in world units.
	/// </summary>
	[Property, Header( "Dimensions" )]
	public Vector2 Size { get; set { field = value; _inputVersion++; } } = 1;

	/// <summary>
	/// Scale the width and height by this value
	/// </summary>
	[Property]
	public ParticleFloat Scale { get; set { field = value; _inputVersion++; } } = 1;

	/// <summary>
	/// Rotation angle of the decal in degrees
	/// </summary>
	[Property]
	public ParticleFloat Rotation { get; set { field = value; _inputVersion++; } } = new ParticleFloat( 0, 360 );

	/// <summary>
	/// The depth of the decal in world units. This is how far the decal extends into the surface it is projected onto.
	/// </summary>
	[Property]
	public float Depth { get; set { field = value; _inputVersion++; } } = 8;

	/// <summary>
	/// Parallax depth strength of the decal
	/// </summary>
	[Property, Header( "Properties" )]
	public ParticleFloat Parallax { get; set { field = value; _inputVersion++; } } = 1;

	/// <summary>
	/// Tints the color of the decal's albedo and can be used to adjust the overall opacity of the decal.
	/// </summary>
	[Property]
	public ParticleGradient ColorTint { get; set { field = value; _inputVersion++; } } = Color.White;

	/// <summary>
	/// Controls the opacity of the decal's color texture without reducing the impact of the normal or rmo texture.
	/// Set to 0 to create a normal/rmo only decal masked by the color textures alpha.
	/// </summary>
	[Property, Range( 0, 1 )]
	public ParticleFloat ColorMix { get; set { field = value; _inputVersion++; } } = 1.0f;

	/// <summary>
	/// Attenuation angle controls how much the decal fades at an angle.
	/// At 0 it does not fade at all. Up to 1 it fades the most.
	/// </summary>
	[Property, Range( 0, 1 )]
	public float AttenuationAngle { get; set { field = value; _inputVersion++; } } = 1.0f;

	/// <summary>
	/// Adjusts the opacity mask based on the height map. At 1 decal is fully visible, and at 0 it goes invisible.
	/// This setting requires a valid height map on your decals.
	/// </summary>
	[Property, Header( "Height Coverage Mask" ), Range( 0, 1 )]
	public ParticleFloat CoverageAmount { get; set { field = value; _inputVersion++; } } = 1.0f;

	/// <summary>
	/// Controls the smoothness of height coverage. No fade at 0, maximum fade at 0.5.
	/// </summary>
	[Property, Range( 0.0f, 0.5f )]
	public float CoverageRange { get; set { field = value; _inputVersion++; } } = 0.07f;

	/// <summary>
	/// Duration of fade-in transition for this decal when it is spawned, based on height coverage and heightmap texture.
	/// 0 will make the fade-in instant. You'll need a valid height map texture on the decal for this effect.
	/// </summary>
	[Property, Range( 0, 2 )]
	public float CoverageFadeIn { get; set { field = value; _inputVersion++; } } = 0.0f;

	float CoverageFadeInDelta => CoverageFadeIn > 0 ? Math.Clamp( (float)(Time.NowDouble - _startTime) / CoverageFadeIn, 0, 1 ) : 1;

	private uint _sortLayer;

	/// <summary>
	/// Determines the order the decal gets rendered in, the higher the layer the more priority it has.
	/// Decals on the same layer get automatically sorted by their GameObject ID.
	/// </summary>
	[Property, Header( "Sorting" )]
	public uint SortLayer
	{
		get => _sortLayer;
		set
		{
			if ( _sortLayer == value ) return;
			_sortLayer = value;
			UpdateSortLayer();
		}
	}

	[Title( "Sheet" )]
	[Property, FeatureEnabled( "SheetSequence", Icon = "apps" )]
	public bool SheetSequence { get; set { field = value; UpdateSequence(); } }

	/// <summary>
	/// Which sequence to use
	/// </summary>
	[Property, Feature( "SheetSequence" ), Range( 0, 255 )]
	public uint SequenceId
	{
		get => _sequenceId;
		set
		{
			if ( _sequenceId == value )
				return;

			_sequenceId = value;

			UpdateSequence();
		}
	}

	void RegisterTransient() => Scene.Get<DecalGameSystem>()?.AddTransient( this );
	void UnregisterTransient() => Scene.Get<DecalGameSystem>()?.RemoveTransient( this );

	protected override void OnEnabled()
	{
		Assert.IsNull( _sceneObject );

		_sceneObject = new DecalSceneObject( Scene.SceneWorld );
		_applied = null;
		_static = null;
		Transform.OnTransformChanged += OnDecalTransformChanged;

		_seed = Random.Shared.Int( 10000 );
		_startTime = Time.NowDouble;
		_isActive = true;

		UpdateSceneObject();
		UpdateToDelta( 0 );

		if ( Transient ) RegisterTransient();
	}

	protected override void OnDisabled()
	{
		Transform.OnTransformChanged -= OnDecalTransformChanged;
		_sceneObject?.Delete();
		_sceneObject = null;

		if ( Transient ) UnregisterTransient();
	}

	bool ITemporaryEffect.IsActive => _isActive;

	void ITemporaryEffect.DisableLooping()
	{
		Looped = false;
	}

	void UpdateCurrentDefinition()
	{
		_def = default;

		// We don't know when the contents of Decals changes, so we
		// re-select every time here, based on the seed.
		if ( Decals is not null && Decals.Count > 0 )
		{
			var id = (int)(Rand( 349 ) * 64);
			_def = Decals[id % Decals.Count];
		}
	}

	void UpdateSceneObject()
	{
		if ( !_sceneObject.IsValid() )
			return;

		UpdateCurrentDefinition();

		if ( _def is null )
		{
			_sceneObject.RenderingEnabled = false;
			return;
		}

		// _sceneObject.ExclusionBitMask = ExclusionLayer;

		_sceneObject.Tags.SetFrom( GameObject.Tags );

		UpdateSortLayer();
		UpdateSequence();
	}

	void UpdateSortLayer()
	{
		if ( !_sceneObject.IsValid() ) return;

		// 24 bits gameobject id / 8 bits user sort layer
		// this way you get automatic sorting with a user layer override
		var bytes = GameObject.Id.ToByteArray();
		_sceneObject.SortOrder = ((uint)(SortLayer & 0xFF) << 24) | (uint)(bytes[0] | (bytes[1] << 8) | (bytes[2] << 16));
	}

	protected override void OnPreRender()
	{
		if ( !_sceneObject.IsValid() )
			return;

		// A static decal comes out the same until something it reads changes
		if ( _static is { } inputs && inputs == CaptureStaticInputs() )
			return;

		var lt = LifeTime.Evaluate( 0.0f, Rand( 2531 ) );

		if ( lt <= 0 )
		{
			UpdateToDelta( 0 );
			_static = IsStatic() ? CaptureStaticInputs() : null;
			return;
		}

		_static = null;

		float d = (float)(Time.NowDouble - _startTime) / lt;

		if ( d >= 1 && !Looped && !Scene.IsEditor )
		{
			_isActive = false;
			d = 1;
		}

		UpdateToDelta( d % 1.0f );
	}

	Vector3 GetDecalVolume( float delta )
	{
		if ( _def is null )
			return 1;

		var scale = Scale.Evaluate( delta, Rand( 238 ) );

		Vector3 size = new Vector3( Depth, Size.x, Size.y );
		size.y *= _def.Width * scale;
		size.z *= _def.Height * scale;
		return size;
	}

	/// <summary>
	/// Get the world bounds of this decal
	/// </summary>
	public BBox WorldBounds => BBox.FromPositionAndSize( Transform.World.Position, GetDecalVolume( 0.5f ) * Transform.World.Scale );

	void UpdateToDelta( float delta )
	{
		UpdateCurrentDefinition();

		if ( _def is null )
		{
			_sceneObject.RenderingEnabled = false;
			_applied = null;
			return;
		}

		var rotation = new Angles( 0, 0, Rotation.Evaluate( delta, Rand( 512 ) ) );
		var size = GetDecalVolume( delta );
		var tx = Transform.World.WithScale( Transform.World.Scale * size );
		tx.Rotation = tx.Rotation * rotation;

		var state = new AppliedState(
			_isActive,
			_def.Tint * ColorTint.Evaluate( delta, Rand( 238 ) ),
			_def.ColorMix * ColorMix.Evaluate( delta, Rand( 324 ) ),
			_def.BlendMode,
			AttenuationAngle,
			_def.CoverageAmount * CoverageAmount.Evaluate( delta, Rand( 493 ) ) * CoverageFadeInDelta,
			CoverageRange,
			Parallax.Evaluate( delta, Rand( 245 ) ) * _def.ParallaxStrength * 0.25f,
			_def.FilterMode,
			tx,
			_def.ColorTexture, _def.NormalTexture, _def.RoughMetalOcclusionTexture, _def.HeightTexture, _def.EmissiveTexture,
			_def.EmissionEnergy,
			_def.ColorTexture?.ContentsVersion ?? 0, _def.NormalTexture?.ContentsVersion ?? 0, _def.RoughMetalOcclusionTexture?.ContentsVersion ?? 0,
			_def.HeightTexture?.ContentsVersion ?? 0, _def.EmissiveTexture?.ContentsVersion ?? 0 );

		// Most decals never change: every set is a native write and a change notification
		if ( _applied == state ) return;
		_applied = state;

		_sceneObject.RenderingEnabled = state.Active;
		_sceneObject.Color = state.Color;
		_sceneObject.ColorMix = state.ColorMix;
		_sceneObject.BlendMode = state.BlendMode;
		_sceneObject.AttenuationAngle = state.AttenuationAngle;
		_sceneObject.CoverageAmount = state.CoverageAmount;
		_sceneObject.CoverageRange = state.CoverageRange;
		_sceneObject.ParallaxStrength = state.ParallaxStrength;
		_sceneObject.SamplerIndex = SamplerState.GetBindlessIndex( new SamplerState { AddressModeU = TextureAddressMode.Clamp, AddressModeV = TextureAddressMode.Clamp, Filter = state.Filter } );
		_sceneObject.Transform = state.Transform;

		_sceneObject.ColorTexture = state.ColorTexture;
		_sceneObject.NormalTexture = state.NormalTexture;
		_sceneObject.RMOTexture = state.RMOTexture;
		_sceneObject.HeightTexture = state.HeightTexture;
		_sceneObject.EmissionTexture = state.EmissionTexture;
		_sceneObject.EmissionEnergy = state.EmissionEnergy;
	}

	AppliedState? _applied;

	void OnDecalTransformChanged() => _inputVersion++;

	// No lifetime and nothing evaluated per frame: every input is fixed until a property, the transform, the chosen definition or its textures change
	bool IsStatic()
	{
		if ( CoverageFadeInDelta < 1 )
			return false;

		return LifeTime.Evaluation != ParticleFloat.EvaluationType.Frame && Scale.Evaluation != ParticleFloat.EvaluationType.Frame
			&& Rotation.Evaluation != ParticleFloat.EvaluationType.Frame && Parallax.Evaluation != ParticleFloat.EvaluationType.Frame
			&& ColorMix.Evaluation != ParticleFloat.EvaluationType.Frame && CoverageAmount.Evaluation != ParticleFloat.EvaluationType.Frame
			&& ColorTint.Evaluation != ParticleGradient.EvaluationType.Frame;
	}

	StaticInputs CaptureStaticInputs()
	{
		UpdateCurrentDefinition();
		var def = _def;

		return new StaticInputs( _inputVersion, def, def?.ChangeVersion ?? 0,
			def?.ColorTexture?.ContentsVersion ?? 0, def?.NormalTexture?.ContentsVersion ?? 0, def?.RoughMetalOcclusionTexture?.ContentsVersion ?? 0,
			def?.HeightTexture?.ContentsVersion ?? 0, def?.EmissiveTexture?.ContentsVersion ?? 0 );
	}

	readonly record struct StaticInputs( int InputVersion, DecalDefinition Definition, int DefinitionVersion,
		int ColorVersion, int NormalVersion, int RMOVersion, int HeightVersion, int EmissionVersion );

	// Versions too: a texture can change what it holds in place (video textures, CopyFrom)
	readonly record struct AppliedState( bool Active, Color Color, float ColorMix, DecalBlendMode BlendMode, float AttenuationAngle,
		float CoverageAmount, float CoverageRange, float ParallaxStrength, FilterMode Filter, Transform Transform,
		Texture ColorTexture, Texture NormalTexture, Texture RMOTexture, Texture HeightTexture, Texture EmissionTexture, float EmissionEnergy,
		int ColorVersion, int NormalVersion, int RMOVersion, int HeightVersion, int EmissionVersion );

	private void UpdateSequence()
	{
		if ( !_sceneObject.IsValid() )
			return;

		_sceneObject.SequenceIndex = SheetSequence ? SequenceId % 255 : 0;
	}

	/// <summary>
	/// Tags have been updated - lets update our scene object tags
	/// </summary>
	protected override void OnTagsChanged()
	{
		if ( !_sceneObject.IsValid() )
			return;

		_sceneObject.Tags.SetFrom( GameObject.Tags );
	}

	protected override void DrawGizmos()
	{
		if ( !Gizmo.IsSelected )
		{
			// The direction arrow is only legible up close - skip it (and its cone) when the camera is far.
			if ( Gizmo.Camera.Position.Distance( Gizmo.Transform.Position ) > 512.0f )
				return;

			using ( Gizmo.PushScope() )
			{
				Gizmo.Transform = Gizmo.Transform.WithScale( 1 );
				Gizmo.Draw.Arrow( Vector3.Zero, Vector3.Forward * 8.0f, 2, 0.5f );
			}
		}
		else if ( _def is not null )
		{
			var size = GetDecalVolume( 0.5f );

			var box = BBox.FromPositionAndSize( Vector3.Zero, size );
			Gizmo.Draw.LineBBox( box );
		}
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal float Rand( int seed = 0, [CallerLineNumber] int line = 0 )
	{
		int i = _seed + (line * 20) + seed;
		return Game.Random.FloatDeterministic( i );
	}
}
