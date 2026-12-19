using Borealis.Slang;
using System.Buffers.Binary;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Base class for generated Slang materials. Generated properties write fields of the shader's surface (or raw <c>[Material]</c>)
/// record at fixed offsets, with bindless slots for textures. The device checks the generated layout against the
/// compiled shader on first draw.
/// </summary>
public abstract class SurfaceMaterial : GpuMaterial, IStreamDependent, IGeometryShader
{
	bool IGeometryShader.DepthTest => RenderState.DepthTest;
	bool IGeometryShader.DepthWrite => RenderState.DepthWrite;

	byte[] record;
	readonly Dictionary<int, (GpuTexture Texture, bool Srgb)> textures = new();
	int version, stateVersion;

	/// <summary>
	/// Creates a material for <paramref name="shader"/> with the specified record size and layout fingerprint. A null
	/// state layout uses opaque defaults.
	/// </summary>
	protected SurfaceMaterial( string shader, int recordSize, uint layoutHash, SurfaceStateLayout states = null )
	{
		Shader = shader;
		record = new byte[recordSize];
		LayoutHash = layoutHash;
		States = states ?? SurfaceStateLayout.Opaque;
	}

	/// <summary>The shader's file name (<c>rock.shader</c>).</summary>
	public string Shader { get; private set; }

	/// <summary>Layout fingerprint expected by the generated material class.</summary>
	public uint LayoutHash { get; private set; }

	/// <summary>
	/// Clip pixels whose opacity is under the cutoff, in colour and depth passes, whatever the render state says
	/// (<see cref="RenderState"/>).
	/// </summary>
	public bool AlphaTest
	{
		get => alphaTest;
		set
		{
			alphaTest = value;
			MarkChanged();
			Classify();
		}
	}

	bool alphaTest;

	/// <summary>Draw back faces too, their normal turned to the viewer, whatever the render state says (<see cref="RenderState"/>).</summary>
	public bool TwoSided
	{
		get => twoSided;
		set
		{
			twoSided = value;
			MarkChanged();
		}
	}

	bool twoSided;

	/// <summary>For the tests: a depth bias over the shader's (<c>[DepthBias]</c>), as a surface whose field sets one draws.</summary>
	internal (float Constant, float Slope)? TestDepthBias
	{
		get => testDepthBias;
		set
		{
			testDepthBias = value;
			MarkChanged();
		}
	}

	(float Constant, float Slope)? testDepthBias;

	/// <summary>Its render state's defaults and the fields that change it: the shader's.</summary>
	public SurfaceStateLayout States { get; private set; }

	/// <summary>Replace a file material's shader and record between frames, keeping references held by scene draws.</summary>
	private protected void ChangeLayout( string shader, int size, uint hash, SurfaceStateLayout states )
	{
		Shader = shader;
		record = new byte[size];
		LayoutHash = hash;
		States = states ?? SurfaceStateLayout.Opaque;
		textures.Clear();
		Asks.Textures = null;
		Program = null;
		Specialization = null;
		PassesNoted = false;
		MarkChanged();
		Restamp();
	}

	/// <summary>
	/// Resolves shader defaults and <c>[RenderState]</c> fields with the <see cref="AlphaTest"/> and
	/// <see cref="TwoSided"/> overrides. Blended materials draw in the translucent layer.
	/// </summary>
	public SurfaceRenderState RenderState => ResolveState().State;

	Resolved ResolveState()
	{
		var v = StateVersion;
		var known = resolved;
		if ( known is not null && known.Version == v ) return known;
		SurfaceRenderState state;
		lock ( record ) state = States.Resolve( record );
		state = state with { AlphaTest = state.AlphaTest || alphaTest, TwoSided = state.TwoSided || twoSided };
		if ( testDepthBias is var (constant, slope) ) state = state with { DepthBias = constant, SlopeDepthBias = slope };
		var depthOnly = state is { Blend: SurfaceBlend.Opaque, DepthWrite: true, DepthTest: true, DepthBias: 0, SlopeDepthBias: 0, AlphaTest: false, Translucent: false };
		return resolved = new Resolved( v, state, depthOnly );
	}

	sealed record Resolved( int Version, SurfaceRenderState State, bool DepthOnly );

	/// <summary>Whether its render state draws both faces (<see cref="TwoSided"/>, or a field of its shader's).</summary>
	public override bool DrawsTwoSided => RenderState.TwoSided;

	Resolved resolved;

	/// <summary>The compiled shader material used for draws the surface cannot handle, or null.</summary>
	internal BackendMaterial Fallback => fallback;

	BackendMaterial fallback;

	internal void SetFallback( BackendMaterial material )
	{
		fallback = material;
		InvalidateVertexAnimation();
	}

	/// <summary>
	/// Reads the scene flag from the compiled shader when available. Otherwise material attributes override module
	/// defaults derived from the feature values in the material file.
	/// </summary>
	internal bool Attribute( string name, bool fallback )
	{
		var source = Fallback ?? attributes;
		if ( source?.Shader is not null ) return source.Attribute( name, fallback );
		var declared = ModuleAttribute( name ) ?? fallback;
		return source is null ? declared : source.Attribute( name, declared );
	}

	/// <summary>Returns a boolean attribute declared by the surface module for the material's features, or null.</summary>
	private protected virtual bool? ModuleAttribute( string name ) => null;

	BackendMaterial attributes;

	/// <summary>Set where <see cref="Attribute"/> reads from: the <c>.shader</c> material, without its textures.</summary>
	internal void SetAttributes( string path, Borealis.Shaders.ShaderFile shader, Borealis.Source2.Materials.MaterialFile file )
	{
		attributes?.Dispose();
		attributes = shader is not null || file.IntAttributes is { Count: > 0 } ? new BackendMaterial( path, shader, file, null ) : null;
		InvalidateVertexAnimation();
		Restamp();
	}

	/// <summary>
	/// Returns the current feature values and their key for pipeline specialization. Zero denotes an empty feature set.
	/// </summary>
	internal (ulong Key, int[] Values) Features( IReadOnlyList<Borealis.Slang.MaterialField> features )
	{
		if ( features.Count == 0 ) return (0, null);
		var v = StateVersion;
		var known = featureValues;
		if ( known is not null && known.Version == v ) return (known.Key, known.Values);

		var values = new int[features.Count];
		lock ( record )
		{
			for ( int i = 0; i < values.Length; i++ ) values[i] = BinaryPrimitives.ReadInt32LittleEndian( record.AsSpan( features[i].Offset ) );
		}

		var key = FeatureKey( values );
		featureValues = new FeatureValues( v, key, values );
		return (key, values);
	}

	/// <summary>The key <see cref="Features"/> gives these values: never 0.</summary>
	internal static ulong FeatureKey( ReadOnlySpan<int> values )
	{
		var key = 14695981039346656037ul;
		foreach ( var value in values ) key = (key ^ (uint)value) * 1099511628211ul;
		return key | 1;
	}

	sealed record FeatureValues( int Version, ulong Key, int[] Values );

	FeatureValues featureValues;

	/// <summary>What its program's pipelines are specialised for, at a version of it (<see cref="SurfaceProgram.Features"/>).</summary>
	internal sealed record SpecializedFor( int Version, SurfaceProgram Program, SurfaceFeatures Features );

	internal SpecializedFor Specialization { get; set; }

	/// <summary>Its compiled program, once a device found it (<see cref="SurfaceShaders"/>).</summary>
	internal SurfaceProgram Program
	{
		get => program;
		set
		{
			program = value;
			DepthOnlyMayHaveChanged();
		}
	}

	SurfaceProgram program;

	/// <summary>Whether it noted the passes it draws with (<see cref="SurfaceShaders.NoteMaterial"/>): a model's draw calls, or its first draw.</summary>
	internal bool PassesNoted { get; set; }

	/// <summary>Its name, for diagnostics; the shader's by default.</summary>
	public string DisplayName { get; set; }

	/// <summary>Moves on whenever a field changes.</summary>
	public int Version => Volatile.Read( ref version );

	/// <summary>Its record in a device's CPU-driven surface records (<see cref="SurfaceRecords"/>), found there without a lock.</summary>
	internal object RecordSlot;

	/// <summary>
	/// Invalidates cached render state and pipeline features when their inputs change. Ordinary numeric updates can
	/// change the material record without invalidating those caches.
	/// </summary>
	public int StateVersion => Volatile.Read( ref stateVersion );

	/// <summary>
	/// Whether the field at <paramref name="offset"/> can change its render state or feature values: every field, unless the
	/// material knows its layout.
	/// </summary>
	private protected virtual bool AffectsState( int offset ) => true;

	/// <summary>Writes the record with resolved bindless texture slots, using sRGB views for sRGB fields.</summary>
	internal void WriteRecord( Span<byte> into, Func<GpuTexture, bool, int> slot )
	{
		lock ( record )
		{
			record.CopyTo( into );
			foreach ( var (offset, (texture, srgb)) in textures )
				BinaryPrimitives.WriteInt32LittleEndian( into[offset..], texture is null ? 0 : slot( texture, srgb ) );
		}
	}

	/// <summary>Bytes in the record.</summary>
	internal int RecordSize => record.Length;

	void MarkChanged()
	{
		Interlocked.Increment( ref stateVersion );
		DepthOnlyMayHaveChanged();
		Interlocked.Increment( ref version );
	}

	void MarkChanged( int offset, int words = 1 )
	{
		var state = false;
		for ( int i = 0; i < words; i++ )
		{
			if ( !AffectsState( offset + i * 4 ) ) continue;
			Interlocked.Increment( ref stateVersion );
			DepthOnlyMayHaveChanged();
			state = true;
			break;
		}

		Interlocked.Increment( ref version );
		if ( state ) Classify();
	}

	// Its blend and alpha test when Classify last looked (bit 0 translucent, bit 1 alpha tested), -1 before
	int classifiedAs = -1;

	/// <summary>
	/// Restamps the material when its translucency or alpha-test classification changes so meshes can rebuild.
	/// </summary>
	void Classify()
	{
		var state = RenderState;
		var now = (state.DrawsTranslucent ? 1 : 0) | (state.AlphaTest ? 2 : 0);
		if ( Interlocked.Exchange( ref classifiedAs, now ) != now ) Restamp();
	}

	/// <summary>A texture field.</summary>
	protected GpuTexture GetTexture( int offset )
	{
		lock ( record ) return textures.TryGetValue( offset, out var t ) ? t.Texture : null;
	}

	/// <summary>Set a texture field; <paramref name="srgb"/> reads it through its sRGB view.</summary>
	protected void SetTexture( int offset, GpuTexture texture, bool srgb )
	{
		List<StreamedTexture> streamed = null;
		lock ( record )
		{
			textures[offset] = (texture, srgb);
			foreach ( var (t, _) in textures.Values )
			{
				if ( t is BackendTexture { Stream: { } stream } ) (streamed ??= new()).Add( stream );
			}
		}

		Asks.Textures = streamed?.ToArray();
		MarkChanged();
	}

	/// <summary>The texture sizes its draws ask for, for its streamed textures.</summary>
	internal MaterialAsks Asks { get; } = new();

	void IStreamDependent.TexturesChanged()
	{
		MarkChanged();
		((IStreamDependent)Fallback)?.TexturesChanged();
	}

	/// <summary>A float field.</summary>
	protected float GetFloat( int offset )
	{
		lock ( record ) return BinaryPrimitives.ReadSingleLittleEndian( record.AsSpan( offset ) );
	}

	/// <summary>Set a float field.</summary>
	protected void SetFloat( int offset, float value ) => Write( offset, value );

	/// <summary>A float2 field.</summary>
	protected Vector2 GetVector2( int offset ) => new( GetFloat( offset ), GetFloat( offset + 4 ) );

	/// <summary>Set a float2 field.</summary>
	protected void SetVector2( int offset, Vector2 value ) => Write( offset, value.x, value.y );

	/// <summary>A float3 field.</summary>
	protected Vector3 GetVector3( int offset ) => new( GetFloat( offset ), GetFloat( offset + 4 ), GetFloat( offset + 8 ) );

	/// <summary>Set a float3 field.</summary>
	protected void SetVector3( int offset, Vector3 value ) => Write( offset, value.x, value.y, value.z );

	/// <summary>A float4 field.</summary>
	protected Vector4 GetVector4( int offset ) => new( GetFloat( offset ), GetFloat( offset + 4 ), GetFloat( offset + 8 ), GetFloat( offset + 12 ) );

	/// <summary>Set a float4 field.</summary>
	protected void SetVector4( int offset, Vector4 value ) => Write( offset, value.x, value.y, value.z, value.w );

	/// <summary>An int, uint or bool field.</summary>
	protected int GetInt( int offset )
	{
		lock ( record ) return BinaryPrimitives.ReadInt32LittleEndian( record.AsSpan( offset ) );
	}

	/// <summary>Set an int, uint or bool field.</summary>
	protected void SetInt( int offset, int value )
	{
		lock ( record ) BinaryPrimitives.WriteInt32LittleEndian( record.AsSpan( offset ), value );
		MarkChanged( offset );
	}

	void Write( int offset, params ReadOnlySpan<float> values )
	{
		lock ( record )
		{
			for ( int i = 0; i < values.Length; i++ ) BinaryPrimitives.WriteSingleLittleEndian( record.AsSpan( offset + i * 4 ), values[i] );
		}

		MarkChanged( offset, values.Length );
	}

	/// <inheritdoc/>
	public override string Name => DisplayName ?? Shader;

	/// <inheritdoc/>
	public override bool IsTranslucent => RenderState.DrawsTranslucent;

	/// <inheritdoc/>
	public override bool IsAlphaTest => RenderState.AlphaTest;

	/// <summary>An opaque alpha-tested surface: its GPU-driven depth and forward pixel entries clip the fade's dither too.</summary>
	public override bool DithersLodFade => RenderState is { AlphaTest: true, Translucent: false };

	/// <summary>The scene requests a frame-buffer copy through the material's <c>bWantsFBCopyTexture</c> attribute.</summary>
	public override bool ReadsFrameBuffer => false;

	/// <summary>Never: a surface draws its depth with its own pass (vertices it moves, opacity it clips).</summary>
	public override bool ShadowFastPath => false;

	/// <summary>
	/// A compiled surface can share the depth-only material when it leaves vertices in place, tests and writes depth,
	/// and draws opaque without alpha test or bias. Two-sided surfaces use the two-sided depth material.
	/// </summary>
	public override bool DepthOnlyNow => Program is { Displaces: false, Stale: false } && ResolveState().DepthOnly;

	/// <summary>Until its program is found, or while a hotload has dropped it.</summary>
	public override bool DepthOnlyPending => Program is null or { Stale: true };

	/// <summary>Once its program has compiled: whether its vertex stage is its own (<see cref="SurfaceProgram.PlacesVertices"/>).</summary>
	public override bool? PlacesVertices => Program is { Stale: false } program ? program.PlacesVertices : null;

	/// <summary>
	/// A translucent or non-depth-writing surface can skip depth drawing once its program is known to have neither a
	/// translucent depth pass nor a fallback material.
	/// </summary>
	public override bool DrawsNoDepth => fallback is null && Program is { Stale: false } program && (RenderState.Translucent || !RenderState.DepthWrite)
		&& program.Pass( BackendContext.DepthTranslucentPass ) is null;

	/// <summary>
	/// Whether its module declares <c>BoolAttribute( AnimatesVertices, true )</c> for its feature values (<see cref="Attribute"/>).
	/// Known from the start: <see cref="Attribute"/> reads its <c>.shader</c> material and its module's declarations, not its
	/// program, so a material nothing draws (a LOD that's never near enough) doesn't leave its objects asked each frame.
	/// </summary>
	public override bool? AnimatesVertices
	{
		get
		{
			var version = Volatile.Read( ref attributeVersion );
			if ( animatedVersion == version ) return true;
			if ( staticVersion == version ) return false;
			return ResolveVertexAnimation( version );
		}
	}

	// Publishing just the matching version keeps the result atomic across reloads.
	int attributeVersion = 1;
	volatile int animatedVersion;
	volatile int staticVersion;

	bool? ResolveVertexAnimation( int version )
	{
		if ( (Fallback ?? attributes) is { Shader: not null } compiled )
			return compiled.AnimatesVertices;

		// A fallback can reload independently of this surface.
		if ( Fallback is not null ) return Attribute( "AnimatesVertices", false );

		var moves = Attribute( "AnimatesVertices", false );
		if ( moves ) animatedVersion = version;
		else staticVersion = version;
		return moves;
	}

	// Reloading attributes needn't change the render pass or force meshes to be reclassified.
	private protected void InvalidateVertexAnimation() => Interlocked.Increment( ref attributeVersion );

	/// <summary>
	/// Once its program has compiled: whether its module declares <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c>
	/// (<see cref="GpuMaterial.ReadsSunShadowsOffSurfaces"/>).
	/// </summary>
	internal override bool ReadsSunShadowsOffSurfaces => Program is { Stale: false } && Attribute( "ReadsSunShadowsOffSurfaces", false );

	/// <summary>Surface lighting samples baked light and occlusion from probes when the object has no lightmap.</summary>
	public override bool NeedsLightProbe => true;

	/// <inheritdoc/>
	public override ulong SimilarityKey => (ulong)StringComparer.OrdinalIgnoreCase.GetHashCode( Shader );

	/// <inheritdoc/>
	public override void Dispose()
	{
		Interlocked.Exchange( ref fallback, null )?.Dispose();
		Interlocked.Exchange( ref attributes, null )?.Dispose();
	}
}
