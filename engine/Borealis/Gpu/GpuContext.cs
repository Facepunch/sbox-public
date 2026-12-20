namespace Borealis.Gpu;

/// <summary>
/// Records GPU work for a frame: frame contexts set up, segment contexts record passes (<c>CRenderBatchList</c>). The
/// <see cref="GpuDevice"/> makes them. Shader parameters form frame, segment and draw levels, so concurrent recording stays
/// isolated.
/// </summary>
internal abstract class GpuContext : IDisposable
{
	/// <summary>
	/// This thread's segment context, for engine drawing that records into it.
	/// </summary>
	[ThreadStatic] internal static GpuContext Recording;

	static GpuDevice Device => RenderHost.Current.Device;

	/// <summary>Whether the device has an async compute queue.</summary>
	public static bool SupportsAsyncCompute => Device.SupportsAsyncCompute;

	/// <summary>Whether the device can take an indirect draw count from a buffer.</summary>
	public static bool SupportsDrawIndirectCount => Device.SupportsDrawIndirectCount;

	/// <summary>Allocate vertex-cache space this frame and return its first vertex, or -1 when the frame has none left.</summary>
	public static int AllocateVertexCache( int vertices ) => Device.AllocateVertexCache( vertices );

	/// <summary>Where a queued morph is in the atlas, once generated.</summary>
	public static Vector4 MorphSubrect( int handle ) => Device.MorphSubrect( handle );

	/// <summary>The time shaders see this frame.</summary>
	public static float RenderTime => RenderHost.Current.RenderTime ?? Device.RenderTime;

	/// <summary>A zeroed constant buffer beyond per-frame limits. Free with <see cref="DestroyConstantBuffer"/>.</summary>
	public static IntPtr CreateConstantBuffer( int size ) => Device.CreateConstantBuffer( size );

	/// <summary>Free a buffer from <see cref="CreateConstantBuffer"/>.</summary>
	public static void DestroyConstantBuffer( IntPtr buffer ) => Device.DestroyConstantBuffer( buffer );

	/// <summary>Whether a texture exists on the GPU.</summary>
	public static bool HasData( GpuTexture texture ) => texture is { IsValid: true };

	/// <summary>A texture's bindless sRGB index through its own dimension.</summary>
	public static uint BindlessIndex( GpuTexture texture ) => (uint)texture.ViewIndex( true, TextureViewDimension.Default );

	/// <summary>A material's similarity key.</summary>
	public static ulong SimilarityKey( GpuMaterial material ) => material.SimilarityKey;

	/// <summary>A GPU timing or debug marker scope, from <see cref="BeginGpuScope"/>.</summary>
	public readonly record struct GpuScope( IntPtr Marker, bool Pix );

	/// <summary>Record on the async compute queue: compute only. Set before <see cref="Begin"/>.</summary>
	public abstract bool AsyncCompute { get; set; }

	internal abstract bool GpuScopesEnabled { get; }

	/// <summary>Whether this is the frame's setup context.</summary>
	internal abstract bool IsFrame { get; }

	internal abstract bool IsRecording { get; }

	/// <summary>This context's frame or pass parameters.</summary>
	internal abstract ShaderParameters Attributes { get; }

	/// <summary>Full and similar-material binds this context's draws have made, ever.</summary>
	internal abstract (int Full, int Similar) MaterialBinds { get; }

	/// <summary>Last targets, viewport and depth range; restored after custom drawing.</summary>
	internal abstract StageTarget Bound { get; }

	/// <summary>Current view-constant key; null for unknown or unkeyed shadow constants.</summary>
	internal abstract ViewConstantsKey? ViewConstants { get; }

	/// <summary>Prepass overlay-stencil mode; reset for each recording and pass.</summary>
	public abstract OverlayStencil OverlayStencil { get; set; }

	/// <summary>
	/// The tools view colour draws take (<see cref="ToolsViews"/>): each draws with its own vertex stage and the engine's
	/// <c>tools_view</c> pixel stage. Set by the layer around its draws; reset for each recording and pass.
	/// </summary>
	public abstract ToolsPass ToolsPass { get; set; }

	/// <summary>
	/// The layer's opaque draws had their depth drawn just before, by the same draws (GameOverlay after GameOverlay Depth):
	/// their colour tests it and doesn't write it again, so a pixel stage that can discard keeps early depth testing. Set by
	/// the layer around its draws; reset for each recording and pass.
	/// </summary>
	public abstract bool DepthDrawnFirst { get; set; }

	/// <summary>
	/// Draw meshes two-sided whatever their materials cull: a <c>.shader</c> material with its variant's two-sided twin
	/// (<c>ShaderVariant.TwoSided</c>), a surface's depth with culling off. Set by the mesh feature around a
	/// shadow view's draws of an object that casts from both faces (<see cref="MeshObject.ShadowTwoSided"/>); reset for each
	/// recording and pass.
	/// </summary>
	public abstract bool TwoSided { get; set; }

	/// <summary>The frame's instance ids, which draws bind at their first instance.</summary>
	public abstract GpuBuffer<uint> InstanceIds { get; set; }

	/// <summary>The frame's transform buffer whose instance ids <see cref="InstanceIds"/> are (a view's context takes its frame's).</summary>
	internal TransformBuffer Transforms { get; set; }

	/// <summary>The frame's occlusion culler, whose culled ids and arguments culled draws read.</summary>
	public abstract OcclusionCuller Occlusion { get; set; }

	/// <summary>Record a frame segment into its own or a shared context.</summary>
	public abstract void BeginSegment( GpuContext frame, GpuContext shared );

	/// <summary>Begin recording into an owned or shared context. Only the owner submits a shared context.</summary>
	public abstract void Begin( GpuContext shared = null );

	/// <summary>
	/// After <see cref="BeginSegment"/> into a context of its own: the segment carries on the draws of the segment submitted
	/// before it (<paramref name="fromPrevious"/>), or the next one carries on its own (<paramref name="intoNext"/>), on the
	/// same targets, so their rendering can be one scope on the GPU. A device that places its own render passes ignores it.
	/// </summary>
	internal virtual void CarryRendering( bool fromPrevious, bool intoNext ) { }

	/// <summary>
	/// After <see cref="BeginSegment"/> into a context of its own: the frame's shape up to and including this segment (its
	/// segments and what each records). A device tracking texture layouts per list can start the list from where the lists
	/// before leave each texture, learnt the last time the frame had this shape, rather than move them at submission.
	/// </summary>
	internal virtual void PlanLayouts( int shape ) { }

	/// <summary>
	/// Finish a segment on its recording thread when the context has no further work before <see cref="Submit"/>.
	/// Devices may end the rendering scope, timer and command buffer here or during submission.
	/// </summary>
	internal virtual void FinishRecording() { }

	/// <summary>Submit after earlier work and end recording.</summary>
	public abstract void Submit();

	/// <summary>Stop recording without submitting.</summary>
	public abstract void End();

	/// <summary>Signal a semaphore when this context's work is done. Once per context, after recording.</summary>
	public abstract GpuSemaphore SignalAtEnd();

	/// <summary>Start this context's work only once another's semaphore has signalled.</summary>
	public abstract void WaitAtBegin( GpuSemaphore semaphore );

	/// <summary>Release the context's own resources.</summary>
	public abstract void Dispose();

	/// <summary>Force a full material bind after external parameter changes or drawing.</summary>
	public abstract void ResetMaterialBind();

	/// <summary>Bind targets, viewport and depth range, reusing unchanged bindings.</summary>
	public abstract void Bind( in StageTarget target );

	/// <summary>Restore cached targets and viewport after engine drawing.</summary>
	internal abstract void RestoreBound();

	/// <summary>Invalidate target, parameter and material caches after external drawing.</summary>
	internal abstract void Invalidate();

	/// <summary>
	/// Count the samples drawn from here to <see cref="EndCount"/> for <paramref name="counted"/> (an occlusion query), given
	/// to <see cref="DrawCallbacks.Counted"/> a few frames later. Nothing while its last frame's counts are still out.
	/// </summary>
	internal virtual void BeginCount( DrawCallbacks counted ) { }

	/// <summary>Stop the count <see cref="BeginCount"/> started, if one is running.</summary>
	internal virtual void EndCount() { }

	/// <summary>Bind the view constants and cache their key.</summary>
	public abstract void SetViewConstants( in ViewConstants constants, ViewConstantsKey? key );

	/// <summary>Cache the frame constants inherited by this segment.</summary>
	internal abstract void InheritViewConstants( ViewConstantsKey key );

	/// <summary>Set a combo.</summary>
	public abstract void SetCombo( StringToken name, int value );

	/// <summary>Set a texture.</summary>
	public abstract void Set( StringToken name, GpuTexture value );

	/// <summary>Set a pass-local combo, reset to zero by <see cref="EndPass"/>.</summary>
	public abstract void SetPassCombo( StringToken name, int value );

	/// <summary>Set a pass-local value, reset to zero by <see cref="EndPass"/>.</summary>
	public abstract void SetPassAttribute( StringToken name, int value );

	/// <summary>Reset pass-local values and overlay stencil.</summary>
	public abstract void EndPass();

	/// <summary>Start a named GPU scope.</summary>
	public abstract GpuScope BeginGpuScope( string name );

	/// <summary>End a scope <see cref="BeginGpuScope"/> started.</summary>
	public abstract void EndGpuScope( GpuScope scope );

	/// <summary>Merge lightmap then object parameters above the context's, for the draws that follow.</summary>
	public abstract void SetObjectAttributes( ShaderParameters objectAttributes, ShaderParameters lightmap = null );

	/// <summary>Compute-skin a mesh's instances into vertex-cache blocks.</summary>
	public abstract bool DispatchSkinning( GpuMaterial skinningShader, RenderMesh mesh, int modelMesh, GpuBuffer transforms, ReadOnlySpan<int> slots, ReadOnlySpan<int> vertexCacheOffsets, int blendWeights,
		GpuBuffer volumes = null, ReadOnlySpan<int> volumeOffsets = default, ReadOnlySpan<int> volumeCounts = default, GpuBuffer anchors = null, ReadOnlySpan<int> anchorOffsets = default, bool morph = false );

	/// <summary>Record queued morphs, before skinning.</summary>
	public abstract void GenerateMorphs();

	/// <summary>Before skinning: earlier vertex shaders finish reading the cache.</summary>
	public abstract void BarrierVertexCacheToWrite();

	/// <summary>After skinning: the writes are visible to vertex shaders.</summary>
	public abstract void BarrierVertexCacheToRead();

	/// <summary>Bind a draw's vertex-cache id streams, after instance ids.</summary>
	public abstract bool BindVertexCacheIds( RenderMesh mesh, in RenderMesh.Draw draw );

	/// <summary>Draw the 2D sky into the bound target.</summary>
	public abstract bool DrawSky( GpuMaterial skyMaterial, Color tint, Rotation rotation, in SkyFog fog, StringToken shaderMode );

	/// <summary>
	/// Make the meshes <see cref="DrawSky"/> and <see cref="DrawFullscreen"/> draw, here, before segments: contexts recording on
	/// workers then find them made.
	/// </summary>
	public virtual void WarmSharedMeshes() { }

	/// <summary>Copy the resolved HDR frame into a texture output (<see cref="RenderOutput.Texture"/>).</summary>
	public abstract void CopyToOutput( in RenderOutput output, Rect viewport );

	/// <summary>The final colour target and whether it's written through an sRGB view.</summary>
	public abstract GpuTexture OutputColor( in RenderOutput output, out bool srgbWrite );

	/// <summary>
	/// Resolve bound MSAA colour into <see cref="ViewTarget.Resolved"/>. HDR colour weights each sample by its tonemapped
	/// brightness at the bound view constants' exposure (Karis); other colour is averaged.
	/// </summary>
	public abstract void Resolve( in RenderOutput output );

	/// <summary>
	/// Resolve a multisampled texture output's scratch into the texture over <paramref name="viewport"/>, the view's: the rest
	/// of the texture keeps what it holds, as a single-sampled output's copy leaves it (<see cref="CopyToOutput"/>). The scratch
	/// holds what draws after post processing, already tonemapped, so its samples are averaged.
	/// </summary>
	public abstract void ResolveScratch( in RenderOutput output, RectInt viewport );

	/// <summary>Copy the first array slices or cube faces between equal-sized textures.</summary>
	public abstract void CopyTexture( GpuTexture source, GpuTexture destination, int slices );

	/// <summary>Copy a rectangle of the first slice between textures of the same format.</summary>
	public abstract void CopyTextureRegion( GpuTexture source, GpuTexture destination, int sourceX, int sourceY, int destinationX, int destinationY, int width, int height );

	/// <summary>Make depth writable after pixel-shader reads.</summary>
	public abstract void BarrierToDepthWrite( GpuTexture depth );

	/// <summary>Make depth readable by compute.</summary>
	public abstract void BarrierToComputeRead( GpuTexture depth );

	/// <summary>Make a compute-written texture readable by pixel shaders.</summary>
	public abstract void BarrierComputeToPixelShaderRead( GpuTexture texture );

	/// <summary>Make depth readable by pixel shaders.</summary>
	public abstract void BarrierToPixelShaderRead( GpuTexture depth );

	/// <summary>Set the viewport and depth range.</summary>
	public abstract void SetViewport( Rect rect, float minZ = 0, float maxZ = 1 );

	/// <summary>Clear the bound targets.</summary>
	public abstract void Clear( Color color, bool clearColor = true, bool clearDepth = true );

	/// <summary>Clear a rectangle of the bound depth attachment to reverse-Z far depth, preserving the rest.</summary>
	public abstract void ClearDepthRegion( int x, int y, int width, int height );

	/// <summary>
	/// Fill a texture with a colour at this point in the work, not bound as a target. By default the device fills it now
	/// (<see cref="GpuDevice.Clear"/>).
	/// </summary>
	public virtual void ClearTexture( GpuTexture texture, Color color ) => RenderHost.Current.Device.Clear( texture, color );

	/// <summary>Set a constant buffer's contents for this frame.</summary>
	public abstract void SetConstants<T>( StringToken name, in T value ) where T : unmanaged;

	/// <summary>Write and bind a buffer from <see cref="CreateConstantBuffer"/>.</summary>
	public abstract void SetConstantBuffer<T>( StringToken name, IntPtr buffer, in T value ) where T : unmanaged;

	/// <summary>
	/// Write the view's descriptor set (<c>g_viewSet</c>) from this frame context's attributes - its fog, lighting config,
	/// sun, clusters, lights, decals, shadows, volumes and light modulators, by their attribute names - and bind it for
	/// everything recorded after, here and on the frame's segments. Once a frame, after all of them are set and before
	/// anything reads them; later calls in the frame do nothing. See docs/reference/borealis-static-descriptor-sets.md.
	/// </summary>
	public virtual void WriteViewSet() { }

	/// <summary>Bind a draw's vertex and index buffers.</summary>
	public abstract bool BindGeometry( RenderMesh mesh, in RenderMesh.Draw draw );

	/// <summary>Set a draw's pipeline state for a shader mode.</summary>
	public abstract bool SetRenderState( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, bool vertexCache = false );

	/// <summary>
	/// Draw skinned instances whose vertices come from the vertex cache: the draw's geometry and state with the cache's input
	/// layout, the instance ids, then the cache's vertex ids. A backend can do it in one call that reuses similar-material
	/// state, as <see cref="DrawModel"/> does.
	/// </summary>
	public virtual bool DrawVertexCache( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, int textureSize = TextureSizes.All )
	{
		if ( !BindGeometry( mesh, draw ) ) return false;
		if ( !SetRenderState( material, shaderMode, mesh, draw, depthBias, slopeScaledDepthBias, stripPixelShader, vertexCache: true ) ) return false;

		// Instance ids over the model's stream 1, before the cache's vertex ids
		BindInstances( 1, firstInstance );
		BindVertexCacheIds( mesh, draw );
		DrawIndexedInstanced( draw, instances );
		return true;
	}

	/// <summary>
	/// Bind and draw instances in one call, reusing similar-material state. <paramref name="textureSize"/> is the size in texels
	/// the draw's textures appear at, which texture streaming takes as the mips they need (<see cref="TextureSizes"/>).
	/// </summary>
	public abstract bool DrawModel( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, bool skinned = false, int textureSize = TextureSizes.All );

	/// <summary>Draw the instances occlusion culling kept, from its arguments.</summary>
	public abstract bool DrawModelCulled( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, OcclusionPhase phase, int firstInstance, int argsIndex, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, bool skinned = false, int textureSize = TextureSizes.All );

	/// <summary>
	/// One aggregate's visible fragments for <see cref="DrawGpuDriven"/>: its arguments are <paramref name="Count"/> of the
	/// frame's from <paramref name="FirstArg"/>, its fragments' instances in the transform buffer start at
	/// <paramref name="FirstInstance"/>, and <paramref name="ObjectAttributes"/> are what it would set as object attributes.
	/// <paramref name="Owner"/> is the aggregate, whose fragments (by their arguments' first instance) don't change.
	/// With <paramref name="Instances"/>, it's a mesh draw's <paramref name="Count"/> instances from
	/// <paramref name="FirstInstance"/> instead, each the whole draw, which the caller has already culled: no arguments, no owner.
	/// With a <see cref="ResidentMeshes"/> owner, it's draw <paramref name="Draw"/> of LOD <paramref name="Lod"/> for each of the
	/// group's <paramref name="Count"/> meshes, which the GPU culls, keeping each only where it picks that LOD for it; with
	/// <paramref name="MeshLighting"/>, each mesh's lighting attributes (<paramref name="ObjectAttributes"/> is the first's,
	/// and the rest differ from it only in their lighting records, <see cref="GpuDevice.LightingFreeKey"/>). An aggregate in a
	/// resident list of casters whose settling decides (<see cref="GpuDrivenCull.Filter"/>) has its <paramref name="Moved"/>
	/// word (<see cref="MovedWord"/>) for every fragment; <see cref="MovedNone"/> keeps it in every view.
	/// A <paramref name="Skinned"/> mesh draw's instances are its members' base entries (<see cref="TransformBuffer.AddSkinned"/>);
	/// with <paramref name="VertexCache"/> it draws their skinned vertices from the vertex cache (<c>D_CS_VERTEX_ANIMATION</c>), else
	/// each vertex is skinned by its bone in the vertex shader. Either way its vertices aren't where its mesh's bounds say.
	/// <paramref name="OwnAttributes"/> are a mesh draw's own object attributes, which <paramref name="ObjectAttributes"/> (its
	/// lighting) go under as <see cref="SetObjectAttributes"/> layers them: batches with different sets don't share a bucket.
	/// A mesh draw with <paramref name="DirectSlots"/> doesn't take its instances from the call's transforms: its
	/// <paramref name="Count"/> instances are the consecutive entries from slot <paramref name="FirstInstance"/> of the
	/// <c>g_TransformBuffer</c> its <paramref name="OwnAttributes"/> give (a transform buffer of game code's own), and no view
	/// tests them against a receiver mask by their bounds. A mesh draw with <paramref name="NoHiZ"/> has an instance whose object
	/// opts out of occlusion culling, so the Hi-Z never tests its instances. A batch with <paramref name="DrawIds"/> (game code's
	/// draws: an unculled call draws it as one command of its instances) may draw stages that read their draw's vertex and
	/// instance ids, which are the CPU-driven draw's there. A <paramref name="DirectSlots"/> batch with <paramref name="SameSlot"/> has
	/// every instance at slot <paramref name="FirstInstance"/> (a count of instances of one object).
	/// </summary>
	internal readonly record struct GpuDrivenBatch( GpuMaterial Material, RenderMesh Mesh, RenderMesh.Draw Draw, ShaderParameters ObjectAttributes, bool StripPixelShader, int FirstArg, int Count, int FirstInstance, long Triangles, object Owner, bool Instances = false, int TextureSize = TextureSizes.All, int Lod = 0, ShaderParameters[] MeshLighting = null, uint Moved = MovedNone, bool Skinned = false, bool VertexCache = false, ShaderParameters OwnAttributes = null, bool DirectSlots = false, bool NoHiZ = false, bool DrawIds = false, bool SameSlot = false, bool ShadowTwoSided = false );

	/// <summary>A moved word for a static caster, or for none: kept by every filter that keeps static casters.</summary>
	internal const uint MovedNone = uint.MaxValue;

	/// <summary>
	/// A caster's moved stamp (<see cref="RenderWorld.MovedStamps"/>) as the GPU compares it with a view's
	/// <see cref="GpuDrivenCull.SettledStamp"/>: its frame in the low 31 bits, bit 31 when it's restless; <see cref="MovedNone"/>
	/// for a static one.
	/// </summary>
	internal static uint MovedWord( ulong moved, bool isStatic ) => isStatic ? MovedNone : StampWord( moved & ~Shadows.SettledCasters.Restless ) | ((moved & Shadows.SettledCasters.Restless) != 0 ? 0x80000000u : 0);

	/// <summary>A settled stamp as the GPU compares it (31 bits).</summary>
	internal static uint StampWord( ulong stamp ) => (uint)Math.Min( stamp, 0x7ffffffeul );

	/// <summary>
	/// Select resident shadow casters by their movement stamp. Baked far cascades exclude static casters whose shadows are in the lightmap.
	/// </summary>
	internal enum ResidentFilter
	{
		None,
		Settled,
		SettledNoStatic,
		Unsettled,
	}

	/// <summary>
	/// Resident meshes of one model that draw alike (a <see cref="GpuDrivenBatch"/>'s owner): what the GPU culls them
	/// and picks each one's LOD by. Never changed once made; a change makes another.
	/// </summary>
	internal sealed class ResidentMeshes
	{
		/// <summary>
		/// Each mesh's world bounds (model-space bounds with <see cref="LocalBounds"/>), transform slot, and LOD scale (its largest
		/// scale, or -1 - LOD for a fixed LOD).
		/// </summary>
		public readonly Vector3[] Centers, Extents;

		/// <summary>
		/// Its meshes' bounds are in model space, and the culls place them by each one's transform as it is that frame: a group
		/// with meshes that move (props, objects carried around), which then stay resident, GPU-culled, while they do.
		/// </summary>
		public bool LocalBounds;
		public readonly int[] Slots;
		public readonly float[] LodScales;

		/// <summary>The model's LOD count and switch distances (<see cref="RenderMesh.LodForScreenSize(float, float)"/>).</summary>
		public readonly int LodCount;
		public readonly float[] SwitchDistances;

		/// <summary>Per LOD and draw: what names its visibility, the same in every view and pass, and its records when tinted.</summary>
		public readonly object[][] VisibilityKeys;

		/// <summary>
		/// A model with draw tints: each mesh's slot is the first of a kept run of an entry per draw of every LOD, a LOD's
		/// first at <see cref="TintOffsets"/>, so each draw has records of its own.
		/// </summary>
		public readonly bool Tinted;
		public readonly int[] TintOffsets;

		/// <summary>Switch distances the GPU reads (index 0 is never read): a model with more isn't resident.</summary>
		public const int MaxSwitchDistances = 8;

		/// <summary>
		/// Each mesh's lightmap and light probe attributes in main views, when they aren't all the same object: each mesh then
		/// draws with its own lighting record. Null where every mesh has the same (or none).
		/// </summary>
		public readonly ShaderParameters[] Lightmaps, Probes;

		/// <summary>
		/// In a list of casters whose settling decides (<see cref="GpuDrivenCull.Filter"/>): each mesh's moved word
		/// (<see cref="MovedWord"/>); null in every other list.
		/// </summary>
		public readonly uint[] Moved;

		/// <summary>
		/// Whether its LODs cross-fade, dithered, in the view that owns the fades (a main view's instanced object): those of
		/// its draws whose material dithers it do (<see cref="GpuMaterial.DithersLodFade"/>), the rest switch at once.
		/// </summary>
		public bool FadesLods;

		/// <summary>
		/// Its meshes opt out of occlusion culling (<see cref="MeshObject.OcclusionCulling"/>): a main view's group holds only
		/// meshes that all do or all don't, and the GPU never tests this one's against a Hi-Z.
		/// </summary>
		public bool NoOcclusion;

		/// <summary>
		/// Its meshes fade out with distance and are culled past its end, in every view (<see cref="InstancedMeshObject.Fade"/>):
		/// those of its draws whose material dithers LOD cross-fades dither it, the rest draw until halfway.
		/// </summary>
		public DistanceFade Fade;

		/// <summary>
		/// Whether the GPU fades them: the fade takes the header's last two switch distances, so a model that uses
		/// switch index 6 or 7 doesn't fade.
		/// </summary>
		public bool FadesByDistance => Fade.Fades && SwitchDistances.Length <= MaxSwitchDistances - 2;

		public int Count => Slots.Length;

		public ResidentMeshes( RenderMesh mesh, Vector3[] centers, Vector3[] extents, int[] slots, float[] lodScales, ShaderParameters[] lightmaps = null, ShaderParameters[] probes = null, uint[] moved = null )
		{
			Centers = centers;
			Extents = extents;
			Slots = slots;
			LodScales = lodScales;
			Lightmaps = lightmaps;
			Probes = probes;
			Moved = moved;
			LodCount = mesh.LodCount;
			SwitchDistances = mesh.SwitchDistances.ToArray();
			Tinted = mesh.HasDrawTints;
			TintOffsets = new int[LodCount];
			for ( int lod = 0; lod < LodCount; lod++ ) TintOffsets[lod] = Tinted ? mesh.TintOffsetForLod( lod ) : 0;
			VisibilityKeys = new object[LodCount][];
			for ( int lod = 0; lod < LodCount; lod++ )
			{
				VisibilityKeys[lod] = new object[mesh.DrawsForLod( lod ).Length];
				for ( int d = 0; d < VisibilityKeys[lod].Length; d++ ) VisibilityKeys[lod][d] = new object();
			}
		}
	}

	/// <summary>Whether <see cref="DrawGpuDriven"/> draws anything on this device.</summary>
	internal virtual bool GpuDriven => false;

	/// <summary>
	/// Whether a draw census is counting what this context records (<c>borealislab -drawcensus</c>, debug only): features then
	/// say what each draw is in <see cref="CensusNote"/>, and the frame names its scopes by view. Off, nothing is counted.
	/// </summary>
	internal bool Census;

	/// <summary>While <see cref="Census"/>: what the next model draw is and why it isn't GPU-driven, which the census takes.</summary>
	internal string CensusNote;

	/// <summary>
	/// Before a frame's segments record: get <paramref name="view"/>'s state for <see cref="DrawGpuDriven"/>'s
	/// visibility-driven pass ready (cleared once, here, for every call that then writes into it), its ids made for what this
	/// frame of the view reads of them (<paramref name="reads"/>).
	/// </summary>
	internal virtual void BeginGpuDrivenView( object view, IdsReads reads = IdsReads.None )
	{
	}

	/// <summary>
	/// What this frame of <paramref name="view"/> reads of its prepass's ids, said before anything of the frame begins the view
	/// (<see cref="BeginGpuDrivenView"/>, which resident culling calls before the prepass does).
	/// </summary>
	internal virtual void ReadIds( object view, IdsReads reads )
	{
	}

	/// <summary>
	/// Prepassed cutouts can test for equal depth in the colour pass without writing depth.
	/// Cutouts with material depth bias can write depth because the prepass drew them without bias.
	/// </summary>
	internal bool CutoutsDepthDrawnFirst { get; set; }

	/// <summary>
	/// Whether <paramref name="view"/>'s ids this frame can be resolved (<see cref="GpuDevice.ResolvesIds"/>): its state was
	/// cleared for this frame's prepass, which kept its whole prepass's ids with their instance records. On the frame's
	/// context, after <see cref="BeginGpuDrivenView"/>.
	/// </summary>
	internal virtual bool IdsNormalsReady( object view ) => false;

	/// <summary>
	/// <paramref name="view"/>'s frame reads object motion (<see cref="RenderView.ObjectMotion"/>): its prepass draws its
	/// skinned meshes' ids, and the device's views keep ids the motion can be resolved from while views ask, from the next
	/// frame. Views that stop asking draw as they did without it a couple of frames later.
	/// </summary>
	internal virtual void WantObjectMotion( object view )
	{
	}

	/// <summary>
	/// After <paramref name="view"/>'s depth prepass: the normal of each pixel's triangle, found from its id, into
	/// <paramref name="target"/> (the viewport's size, RGBA16F storage: the world-space normal facing the camera and 1, or
	/// zeros where a pixel has none) and its object motion into <paramref name="motion"/> (the same size and format, against
	/// <paramref name="previousTransforms"/>), from <paramref name="depth"/>, the view's world to clip transform (before y is
	/// negated), its viewport in the depth target and the depth range it draws into. Either target may be null, and its work
	/// is left out. False when it wrote nothing.
	/// </summary>
	internal virtual bool ResolveIdsNormals( object view, GpuTexture depth, GpuTexture target, GpuTexture motion, GpuBuffer previousTransforms, in System.Numerics.Matrix4x4 worldToClip, Rect viewport, float minZ, float maxZ ) => false;

	/// <summary>
	/// A visibility ids view (<see cref="IdsViewLayer"/>): <paramref name="view"/>'s ids this frame as colours, by
	/// <paramref name="mode"/>, into <paramref name="target"/> (the viewport's size, RGBA8 storage: a colour and 1 where a
	/// pixel has an id, transparent black where it has none), from its viewport in the ids target. What came of it.
	/// </summary>
	internal virtual IdsViewResult ResolveIdsView( object view, GpuTexture target, Rect viewport, IdsView mode ) => IdsViewResult.NoIds;

	/// <summary>
	/// In setup, after every view has prepared: cull the views' resident lists (<see cref="GpuDrivenCull.Plan"/>) on the GPU
	/// for the calls that draw them this frame, all at once, where the device can.
	/// </summary>
	internal virtual void CullResident( ReadOnlySpan<GpuDrivenCull> views )
	{
	}

	/// <summary>
	/// After <see cref="CullResident"/>, on the setup's context: the culls it left for after the receiver masks (sun shadow
	/// views', <see cref="GpuDrivenCull.ReceiverMasks"/>), or null. Hand them to <see cref="DispatchDeferredResidentCulls"/>
	/// in the frame, after the masks are made and before the shadow views draw: their draws read what those culls write.
	/// </summary>
	internal virtual object TakeDeferredResidentCulls() => null;

	/// <summary>Dispatch the culls <see cref="TakeDeferredResidentCulls"/> gave, in this context's list.</summary>
	internal virtual void DispatchDeferredResidentCulls( object deferred )
	{
	}

	/// <summary>
	/// The view's culling for <see cref="DrawGpuDriven"/> to repeat on the GPU over every fragment of an aggregate (the
	/// same frustum and size tests the CPU makes): the frustum's six planes, the camera and squared size threshold
	/// (<see cref="Culling.SizeCull"/>), and whether it's a shadow view (fragments that cast no shadow drop out).
	/// </summary>
	internal struct GpuDrivenCull
	{
		public Vector4 Left, Right, Bottom, Top, Near, Far;
		public Vector4 CameraAndThreshold;
		public bool Shadow;

		/// <summary>
		/// A device slot (<see cref="GpuDevice.AcquireCullStats"/>) its culls count what they let through into, else 0: the
		/// batches drawn then count on the device (<see cref="GpuCountedBatches"/>), not by the caller.
		/// </summary>
		public int StatsSlot;

		/// <summary>
		/// The view's world to clip transform (as its vertex shaders take it, before they negate y) and its viewport's size:
		/// what meshlet culling tests a meshlet's screen bounds against the sample grid with.
		/// </summary>
		public System.Numerics.Matrix4x4 WorldToClip;
		public Vector2 ViewportSize;

		/// <summary>
		/// For <see cref="ResidentMeshes"/>: whether they skip the size test (a static shadow cache, kept while the camera
		/// moves), and how their LODs are picked: the root view's camera and tangent of half its field of view, and its
		/// screen width; or, with <see cref="LodTexels"/>, <see cref="LodWidth"/> is the view's texels per unit (the tangent
		/// is then 0, the camera still the root's, which their distance fade measures from).
		/// </summary>
		public bool KeepsSmallMeshes;
		public Vector4 LodCamera;
		public float LodWidth;
		public bool LodTexels;

		/// <summary>
		/// Whether aggregates draw at generated levels in this view, picked by error at <see cref="LodCamera"/> (a view that's
		/// its own root, as the 3D skybox isn't) or, with <see cref="LodTexels"/>, by texels.
		/// </summary>
		public bool GeneratedLods;

		/// <summary>
		/// A main view picking LODs by distance (its root camera's): what may own the frame's LOD fades, where resident meshes
		/// that fade draw both LODs while they cross-fade; null for every other view, whose meshes switch at once.
		/// </summary>
		public object FadeView;

		/// <summary>
		/// Which of its resident list's casters it keeps by when each last moved, against the stamps the far cascade's cache was
		/// drawn at (<see cref="StampWord"/>, as <see cref="Shadows.SettledCasters.SettledBy"/> compares them). The view's own
		/// batches are kept.
		/// </summary>
		public ResidentFilter Filter;
		public uint SettledStamp, RestlessStamp;

		/// <summary>
		/// The view, which the visibility-driven forward pass keeps its ids and lists for; and whether this is its depth
		/// prepass (it may write ids) or a pass that may draw only what owns a sample of them.
		/// </summary>
		public object View;
		public bool Ids, Visibility;

		/// <summary>
		/// With <see cref="GpuDevice.DrawsAggregatesResident"/>: the caller's list of resident batches, the same object every
		/// frame while <see cref="PlanVersion"/> is the same, so the device may keep what it makes of them (buckets, records,
		/// multi-draws) between frames and views of the same kind. Null for a call of only the view's own batches.
		/// </summary>
		public object Plan;
		public int PlanVersion;

		/// <summary>How many of the call's first batches are <see cref="Plan"/>'s; the view's own follow them.</summary>
		public int PlanBatches;

		/// <summary>
		/// Static overlay blending requires batch and fragment order. Cull in this call and emit zero instances for culled fragments to preserve command order.
		/// </summary>
		public bool KeepsOrder;

		/// <summary>
		/// A sun shadow view's receiver masks (<see cref="Shadows.ShadowReceiverMasks"/>) and its mask's byte offset in them: a cull
		/// recorded after the masks are made keeps only casters whose box's footprint across the light meets a set cell. Null for none.
		/// </summary>
		public GpuBuffer ReceiverMasks;
		public int ReceiverMaskAt;
	}

	/// <summary>
	/// Preserve translucent sort order across pipelines by grouping only adjacent batches on the same index page and pipeline.
	/// Once a batch requires fallback, the caller draws it and all following batches in order.
	/// </summary>
	internal bool GpuDrivenInOrder { get; set; }

	/// <summary>
	/// After <see cref="DrawGpuDriven"/>: how many of the call's first batches it drew with their survivors counted on the
	/// device (<see cref="GpuDrivenCull.StatsSlot"/>); the caller counts the rest.
	/// </summary>
	internal int GpuCountedBatches { get; set; }

	/// <summary>
	/// Submit supported aggregate batches as multi-draws and mark them in <paramref name="drawn"/> so the caller can draw the rest.
	/// Devices supporting <paramref name="cull"/> may cull individual fragments on the GPU.
	/// </summary>
	internal virtual void DrawGpuDriven( StringToken shaderMode, ReadOnlySpan<GpuDrivenBatch> batches, ReadOnlySpan<GpuBuffer.IndirectDrawIndexedArguments> args, TransformBuffer transforms, int depthBias, float slopeScaledDepthBias, Span<bool> drawn, in GpuDrivenCull? cull = null )
	{
	}

	/// <summary>Draw an aggregate's fragments, one indirect draw each.</summary>
	public abstract bool DrawModelFragments( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, GpuBuffer args, int firstArg, int count, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, int textureSize = TextureSizes.All );

	/// <summary>Draw the aggregate fragments occlusion culling kept.</summary>
	public abstract bool DrawModelFragmentsCulled( GpuMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, OcclusionPhase phase, int firstInstance, int cullArg, int count, int depthBias = 0, float slopeScaledDepthBias = 0, bool stripPixelShader = false, int textureSize = TextureSizes.All );

	/// <summary>Copy data into a buffer, ordered before later draws.</summary>
	public void UploadBuffer<T>( GpuBuffer buffer, ReadOnlySpan<T> data ) where T : unmanaged => UploadBuffer( buffer, data, 0 );

	/// <summary>Copy data into a buffer from <paramref name="offsetBytes"/> in, ordered before later draws.</summary>
	public abstract void UploadBuffer<T>( GpuBuffer buffer, ReadOnlySpan<T> data, int offsetBytes ) where T : unmanaged;

	/// <summary>
	/// Fill every 32-bit word of <paramref name="buffer"/> with <paramref name="value"/> at this point in the work, readable
	/// after. False where the context can't, and the caller writes it another way.
	/// </summary>
	public virtual bool FillBuffer( GpuBuffer buffer, uint value ) => false;

	/// <summary>
	/// Record consecutive uploads to distinct buffers without synchronizing them with one another.
	/// Only uploads to those buffers may be recorded between this and <see cref="EndBufferUploadBatch"/>.
	/// </summary>
	internal virtual void BeginBufferUploadBatch() { }

	/// <summary>Make the batch's uploads visible to their consumers.</summary>
	internal virtual void EndBufferUploadBatch() { }

	/// <summary>Bind instance ids at <paramref name="firstInstance"/>.</summary>
	public abstract void BindInstances( int stream, int firstInstance );

	/// <summary>Order a buffer's accesses.</summary>
	public abstract void BufferBarrier( GpuBuffer buffer, GpuStage srcStage, GpuAccess srcAccess, GpuStage dstStage, GpuAccess dstAccess );

	/// <summary>Read part of a buffer back once the GPU has written it. The callback runs later, on any thread.</summary>
	public abstract void ReadBuffer( GpuBuffer buffer, int offset, int bytes, GpuReadback callback );

	/// <summary>
	/// Allow one lazy frame copy for this translucent layer; with <paramref name="madeBefore"/>, an earlier part of the layer
	/// made it, and its first reader here only binds it. A multisampled frame resolves into it as <see cref="Resolve"/> resolves it.
	/// </summary>
	public abstract void BeginFrameBufferReads( GpuTexture copy, Rect viewport, bool madeBefore = false );

	/// <summary>
	/// Where on the screen this layer's frame-buffer readers are, set after <see cref="BeginFrameBufferReads"/>: the copy need
	/// only hold what they can read. The whole screen unless set.
	/// </summary>
	internal FrameBufferReadArea FrameBufferReadArea { get; set; } = FrameBufferReadArea.All;

	/// <summary>Stop frame copies after the translucent layer.</summary>
	public abstract void EndFrameBufferReads();

	/// <summary>Copy the frame on its first reader in the layer.</summary>
	public abstract void CopyFrameBuffer();

	/// <summary>Dispatch a compute material with this context's parameters.</summary>
	public abstract void Dispatch( GpuMaterial computeShader, int x, int y, int z );

	/// <summary>Dispatch a compute material with its own parameters.</summary>
	public abstract void Dispatch( GpuMaterial computeShader, ShaderParameters parameters, int x, int y, int z );

	/// <summary>
	/// Return whether the dispatch was recorded. The caller can fall back when a compute stage or shader variant is unavailable.
	/// </summary>
	internal virtual bool TryDispatch( GpuMaterial computeShader, ShaderParameters parameters, int x, int y, int z )
	{
		Dispatch( computeShader, parameters, x, y, z );
		return true;
	}

	/// <summary>Draw a material over the bound target's viewport, with its own parameters and a shader mode.</summary>
	public abstract void DrawFullscreen( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode );

	/// <summary>
	/// <see cref="DrawFullscreen"/>, saying whether it drew: false where it couldn't this time (its pipeline is still being
	/// made, and its draws skipped), for a caller with another way to the same result.
	/// </summary>
	public virtual bool DrawFullscreenNow( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode )
	{
		DrawFullscreen( material, parameters, shaderMode );
		return true;
	}

	/// <summary>
	/// <see cref="DrawFullscreenNow"/> for a draw that must happen (the copy a multisampled output's scratch is seeded with,
	/// which its resolve publishes): its shader's stages and its pipeline are made before it draws, rather than skipped while
	/// they compile or workers make them.
	/// </summary>
	internal virtual bool DrawFullscreenWaiting( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode ) => DrawFullscreenNow( material, parameters, shaderMode );

	/// <summary>
	/// <see cref="DrawFullscreenNow"/> drawn <paramref name="instances"/> times, the vertex shader telling them apart by
	/// <c>SV_InstanceID</c> (and placing each where it wants). False where it couldn't draw, or can't draw instances at all.
	/// </summary>
	internal virtual bool DrawFullscreenInstances( GpuMaterial material, ShaderParameters parameters, StringToken shaderMode, int instances ) => false;

	/// <summary>Order accesses to a texture, leaving it in <paramref name="layout"/>.</summary>
	public abstract void TextureBarrier( GpuTexture texture, GpuStage srcStage, GpuAccess srcAccess, GpuStage dstStage, GpuAccess dstAccess, TextureLayout layout );

	/// <summary>Draw a draw call's indices with the state already bound.</summary>
	public abstract void DrawIndexedInstanced( in RenderMesh.Draw draw, int instanceCount );
}

/// <summary>
/// Receives a buffer read back from the GPU (<see cref="GpuContext.ReadBuffer"/>).
/// </summary>
internal delegate void GpuReadback( Span<byte> data );

/// <summary>
/// How depth prepasses treat overlay (viewmodel) pixels in the stencil.
/// </summary>
internal enum OverlayStencil
{
	/// <summary>Nothing.</summary>
	None,

	/// <summary>Claim overlay pixels at their real depth.</summary>
	Write,

	/// <summary>Exclude claimed overlay pixels from the world prepass.</summary>
	Test,
}

/// <summary>
/// What a frame of a view reads of its depth prepass's visibility ids, known before the prepass records
/// (<see cref="GpuContext.BeginGpuDrivenView"/>): the device makes and keeps them for that.
/// </summary>
[Flags]
internal enum IdsReads
{
	None = 0,

	/// <summary>Normals from the ids (<c>-ids-normals</c>, <c>IdsNormalsLayer</c>).</summary>
	Normals = 1,

	/// <summary>Object motion (<see cref="RenderView.ObjectMotion"/>, <c>IdsNormalsLayer</c>).</summary>
	Motion = 2,

	/// <summary>A tools view of the ids themselves, the whole prepass's (<c>IdsViewLayer</c>, triangles).</summary>
	Triangles = 4,

	/// <summary>A tools view of the instance or draw records the ids name: their second word too.</summary>
	Records = 8,
}
