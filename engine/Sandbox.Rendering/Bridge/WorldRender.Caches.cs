using System.Linq;
using System.Runtime.InteropServices;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// What a <see cref="WorldRender"/> holds besides its objects: meshes made from models, their draw-state variants, shared
/// attribute sets, and deleted objects kept to the end of their frame. Counted for watching that none of it grows for the
/// life of a session (<see cref="SceneBridge.CachesFor"/>).
/// </summary>
internal readonly record struct WorldCacheCounts( int Objects, int Meshes, int FailedMeshes, int Variants, int IdleMeshes,
	int Attributed, int Sharing, int Shareable, int Deleted, long Built, long Evicted, long Reloaded )
{
	public override string ToString()
		=> $"{Objects} objects, {Meshes} meshes ({FailedMeshes} failed), {Variants} variants, {IdleMeshes} idle; attributes {Attributed} tracked, {Sharing} sharing, {Shareable} shareable; {Deleted} deleted; built {Built}, evicted {Evicted}, reloaded {Reloaded}";
}

/// <summary>
/// A world's mesh cache. Each model's <see cref="RenderMesh"/> is made once, and each effective draw state of it (body
/// groups, material group, overrides) once more as a variant, shared by every object in that state so they instance.
/// Objects hold what they draw (<see cref="Hold"/>, <see cref="Release"/>); what none holds is idle, and dropped once it has
/// been idle for <see cref="IdleFrames"/>. A model reloaded since its mesh was made drops the mesh, and the objects drawing
/// it make it again (<see cref="CheckReloads"/>).
/// </summary>
internal sealed partial class WorldRender
{
	/// <summary>
	/// Frames a mesh nothing draws stays cached, so objects spawned and destroyed over and over (shells, gibs) keep reusing it.
	/// </summary>
	const ulong IdleFrames = 300;

	/// <summary>
	/// Frames between looks at what's idle, while something is.
	/// </summary>
	const ulong SweepFrames = 60;

	abstract class CachedMesh
	{
		/// <summary>
		/// The mesh, or for a model, null when it has no render geometry.
		/// </summary>
		public RenderMesh Mesh;

		/// <summary>
		/// The objects drawing it, and for a model its variants.
		/// </summary>
		public int Users;

		public ulong IdleSince;
		public bool Queued, Dropped;
	}

	sealed class CachedModel : CachedMesh
	{
		public Model Model;
		public int Revision;

		/// <summary>For a model whose file wasn't there, the device's miss it was cached under (<see cref="Borealis.Backend.BackendDevice.MissOf"/>), else 0.</summary>
		public long Miss;

		/// <summary>
		/// The device's mesh of the model, which it holds (<see cref="Borealis.Backend.BackendDevice.HoldModel"/>); <see cref="CachedMesh.Mesh"/>
		/// is it with draws whose materials changed since the device made it classified again (<see cref="RenderMesh.Reclassified"/>).
		/// </summary>
		public RenderMesh Source;

		// Variants by a hash of their draw states; hash collisions are checked by value
		public readonly Dictionary<int, List<CachedVariant>> Variants = new();
	}

	sealed class CachedVariant : CachedMesh
	{
		public CachedModel Model;
		public int Hash;
		public RenderMesh.DrawState[] States;

		/// <summary>The held materials its states draw with (<see cref="WorldMaterial"/>), held by it until it's dropped.</summary>
		public string[] Materials;
	}

	readonly Dictionary<Model, CachedModel> models = new();

	// Every mesh an object can hold, by mesh: a model's own and its variants that differ from it
	readonly Dictionary<RenderMesh, CachedMesh> held = new( ReferenceEqualityComparer.Instance );
	readonly List<CachedMesh> idle = new();
	readonly List<RenderMesh.DrawState> drawStates = new();

	// The held materials the draw states being read resolved (VariantFor), and those still being read
	readonly List<string> resolved = new();
	readonly List<string> waiting = new();
	readonly List<SceneObjectDraw> objectDraws = new();
	int variantCount;
	ulong nextSweep;

	int seenReloads = Resource.Reloads;
	long built, evicted, reloaded;

	/// <summary>
	/// What the world holds in its caches now.
	/// </summary>
	public WorldCacheCounts Caches
	{
		get
		{
			int deleted;
			lock ( gate ) deleted = deletedFrames.Count;

			var failed = models.Count( x => x.Value.Mesh is null );
			var unused = idle.Count( x => x.Users == 0 && !x.Dropped );
			return new WorldCacheCounts( added, models.Count - failed, failed, variantCount, unused,
				attributed.Count, sharing.Count, shareable.Count, deleted + lingering.Count, built, evicted, reloaded );
		}
	}

	/// <summary>
	/// A model's cached mesh, made the first time it's asked for. One without render geometry is cached as such, and tried
	/// again once the model reloads or nothing has asked for it for a while.
	/// </summary>
	CachedModel ModelFor( Model model )
	{
		if ( model is null ) return null;
		if ( models.TryGetValue( model, out var cached ) ) return cached;

		var mesh = MirrorContent.Mesh( model, out var pending, pin: false );
		// Don't cache incomplete loads. A missing mesh after loading is a real negative result.
		if ( pending )
		{
			loading.Add( model );
			return null;
		}

		// The device keeps the mesh it made, whose draws' flags are their materials' when it was made: one reloaded since (opaque
		// to glass) is classified as it is now
		var miss = mesh is null && !model.IsProcedural && MirrorContent.Gpu is { AsyncModels: true } device ? device.MissOf( MirrorContent.FilePath( model ) ) : 0;
		cached = new CachedModel { Model = model, Source = mesh, Mesh = mesh?.Reclassified(), Revision = model.Revision, Miss = miss };
		models[model] = cached;
		if ( mesh is not null )
		{
			held[cached.Mesh] = cached;

			// Held while it's cached here: a model no world caches is freed after a while (BackendDevice.ReleaseModel)
			MirrorContent.Gpu?.HoldModel( mesh );
		}
		built++;

		// Idle until something holds it
		Idle( cached );
		return cached;
	}

	/// <summary>
	/// The mesh an object draws: its model's, with the object's effective draw states applied, shared with every object in the
	/// same states so they still instance.
	/// </summary>
	RenderMesh VariantFor( SceneObject sceneObject, CachedModel model, out bool waitsForMaterials )
	{
		waitsForMaterials = false;
		if ( model?.Mesh is not { } mesh ) return null;

		// Worked out in managed code. The held materials it resolves are noted, for a variant made of them to hold; those still
		// being read, for the object to wait for (null, drawing what it drew of the same model meanwhile: ApplyMesh)
		resolved.Clear();
		waiting.Clear();
		var outer = resolvingMaterials;
		var outerWaiting = waitingMaterials;
		resolvingMaterials = resolved;
		waitingMaterials = MirrorContent.Gpu is { AsyncModels: true } ? waiting : null;
		try
		{
			if ( sceneObject.ResolvesDraws ) SceneNative.ReadManagedDraws( sceneObject, objectDraws, drawStates, MaterialResolver );
			else drawStates.Clear();
		}
		finally
		{
			resolvingMaterials = outer;
			waitingMaterials = outerWaiting;
		}

		if ( waiting.Count > 0 )
		{
			foreach ( var path in waiting ) WaitForTexture( path, sceneObject, SceneObjectChange.Material );
			waitsForMaterials = true;
			return null;
		}

		if ( drawStates.Count == 0 ) return mesh;

		// Compare hash matches against scratch data; allocate only for new variants.
		var states = CollectionsMarshal.AsSpan( drawStates );
		var hasher = new HashCode();
		foreach ( var state in states ) hasher.Add( state );
		var hash = hasher.ToHashCode();

		if ( !model.Variants.TryGetValue( hash, out var candidates ) ) model.Variants[hash] = candidates = new();

		foreach ( var candidate in candidates )
		{
			if ( states.SequenceEqual( candidate.States ) ) return candidate.Mesh;
		}

		var kept = states.ToArray();
		var variant = new CachedVariant { Model = model, Hash = hash, States = kept, Mesh = mesh.WithDraws( kept ), Materials = resolved.Count > 0 ? [.. resolved] : null };
		CountMaterials( variant.Materials, 1 );
		candidates.Add( variant );
		variantCount++;

		// States that change nothing draw the model's own mesh, and go with it
		if ( variant.Mesh == mesh ) return mesh;

		held[variant.Mesh] = variant;
		model.Users++;
		built++;
		Idle( variant );
		return variant.Mesh;
	}

	/// <summary>
	/// An object starts drawing a mesh.
	/// </summary>
	void Hold( RenderMesh mesh )
	{
		if ( mesh is not null && held.TryGetValue( mesh, out var cached ) ) cached.Users++;
	}

	/// <summary>
	/// An object stops drawing a mesh. A mesh dropped since (a reload) isn't held any more, and is let go of without counting.
	/// </summary>
	void Release( RenderMesh mesh )
	{
		if ( mesh is not null && held.TryGetValue( mesh, out var cached ) && --cached.Users == 0 ) Idle( cached );
	}

	void Idle( CachedMesh cached )
	{
		cached.IdleSince = Application.FrameCount;
		if ( cached.Queued ) return;

		cached.Queued = true;
		idle.Add( cached );
	}

	/// <summary>
	/// Drop what nothing has drawn for <see cref="IdleFrames"/>. Looks only while something is idle, every
	/// <see cref="SweepFrames"/>, so a world whose objects come and go no more than that costs nothing. Dropping only lets go
	/// of the world's references: a frame still recording a mesh holds it in its draw lists, and the model's GPU buffers are
	/// the native model's, which the device destroys once frames using them are done.
	/// </summary>
	void SweepCaches( ulong frame )
	{
		SweepMaterials();
		if ( idle.Count == 0 || frame < nextSweep ) return;
		nextSweep = frame + SweepFrames;

		// A variant dropped idles its model at the end of the list, for a later sweep
		var kept = 0;
		for ( int i = 0; i < idle.Count; i++ )
		{
			var cached = idle[i];
			if ( cached.Users > 0 || cached.Dropped )
			{
				cached.Queued = false;
				continue;
			}

			if ( frame - cached.IdleSince < IdleFrames )
			{
				idle[kept++] = cached;
				continue;
			}

			cached.Queued = false;
			if ( cached is CachedModel { Mesh: null } failed ) RetryFailed( failed.Model );
			Drop( cached );
			evicted++;
		}

		idle.RemoveRange( kept, idle.Count - kept );
	}

	/// <summary>
	/// Take a mesh out of the cache, and a model's variants with it.
	/// </summary>
	void Drop( CachedMesh cached )
	{
		cached.Dropped = true;

		switch ( cached )
		{
			case CachedVariant variant:
				held.Remove( variant.Mesh );
				var candidates = variant.Model.Variants[variant.Hash];
				candidates.Remove( variant );
				if ( candidates.Count == 0 ) variant.Model.Variants.Remove( variant.Hash );
				variantCount--;
				CountMaterials( variant.Materials, -1 );
				if ( !variant.Model.Dropped && --variant.Model.Users == 0 ) Idle( variant.Model );
				break;

			case CachedModel model:
				if ( model.Mesh is not null )
				{
					held.Remove( model.Mesh );
					MirrorContent.Gpu?.ReleaseModel( model.Source );
				}

				if ( models.GetValueOrDefault( model.Model ) == model ) models.Remove( model.Model );

				foreach ( var (_, list) in model.Variants )
				{
					foreach ( var variant in list )
					{
						variant.Dropped = true;
						variantCount--;
						CountMaterials( variant.Materials, -1 );
						if ( variant.Mesh == model.Mesh ) continue;
						held.Remove( variant.Mesh );
					}
				}

				model.Variants.Clear();
				break;
		}
	}

	// Reload scratch: meshes dropped, models without geometry dropped, and aggregates to make again
	readonly List<CachedModel> stale = new();
	readonly HashSet<RenderMesh> staleMeshes = new( ReferenceEqualityComparer.Instance );
	readonly HashSet<Model> staleFailed = new();
	readonly List<SceneObject> remake = new();

	// The world's objects, looked through after a reload
	readonly List<SceneObject> reloadCheck = new();

	// Models loading asynchronously on Borealis.Vulkan (MirrorContent.Mesh), and those whose files are now read
	readonly HashSet<Model> loading = new();
	readonly HashSet<Model> loaded = new();

	// What waits for each loading model: objects drawing it and aggregates made of it (WaitFor). Looking through every
	// object each time a model loaded cost a map's first seconds ~80 ms of native calls
	readonly Dictionary<Model, HashSet<SceneObject>> modelWaiters = new();

	// What drew nothing because its model has no mesh (its file wasn't there, or had no render geometry), by model: applied
	// again when the model's cached failure goes, idle or reloaded, rather than every object looked through
	readonly Dictionary<Model, HashSet<SceneObject>> failedWaiters = new();

	// Models whose cached failure went, whose objects are applied again this frame
	readonly HashSet<Model> retryFailed = new();

	/// <summary>
	/// Note that <paramref name="sceneObject"/> drew nothing of <paramref name="model"/>: while it's still loading
	/// <see cref="CheckLoaded"/> applies it again, and once its cached failure goes so does <see cref="RetryFailed"/>.
	/// </summary>
	void WaitFor( Model model, SceneObject sceneObject )
	{
		var waiting = loading.Contains( model ) ? modelWaiters : models.TryGetValue( model, out var cached ) && cached.Mesh is null ? failedWaiters : null;
		if ( waiting is null ) return;
		if ( !waiting.TryGetValue( model, out var waiters ) ) waiting[model] = waiters = new();
		waiters.Add( sceneObject );
	}

	/// <summary>A model's cached failure went: what drew nothing of it is applied again (<see cref="CheckReloads"/>).</summary>
	void RetryFailed( Model model )
	{
		if ( failedWaiters.ContainsKey( model ) ) retryFailed.Add( model );
	}

	/// <summary>Whether <paramref name="mesh"/>, one an object draws, is <paramref name="model"/>'s own or a variant of it.</summary>
	bool DrawsModel( RenderMesh mesh, Model model ) => mesh is not null && held.TryGetValue( mesh, out var cached ) && (cached as CachedModel ?? (cached as CachedVariant)?.Model)?.Model == model;

	/// <summary>
	/// Whether an object whose model changed to <paramref name="model"/>, still being made, keeps drawing <paramref name="mesh"/>,
	/// the one it replaces, until it's made (<see cref="CheckLoaded"/> applies the object again then): a rigid mesh the cache
	/// still holds. Not a skinned one, whose pose, morphs and bounds the object would take from the new model's meanwhile, nor
	/// one a reload dropped (<see cref="CheckReloads"/>), whose model is being made again.
	/// </summary>
	bool KeepsWhileMade( RenderMesh mesh, Model model ) => mesh is { IsSkinned: false } && held.ContainsKey( mesh ) && loading.Contains( model );

	/// <summary>
	/// Apply again an object that waited for a model: a mesh asked for its model again, whether it drew nothing meanwhile or
	/// kept the mesh its model replaced (<c>ApplyMesh</c>), one that made no render object (an aggregate, or a model's object
	/// made of one) made again.
	/// </summary>
	void ApplyAgain( SceneObject sceneObject )
	{
		if ( !sceneObject.IsValid() || !Added( sceneObject, out var obj ) ) return;
		if ( obj is MeshObject or InstancedMeshObject ) Later( sceneObject, SceneObjectChange.Model );
		else if ( obj is null && sceneObject.OwnsRenderObject ) remake.Add( sceneObject );
	}

	/// <summary>Models loading asynchronously, which what draws them waits for.</summary>
	public int ModelsLoading => loading.Count;

	// Readiness is per resource path; merge repeated requests to rewrite the same object.
	readonly Dictionary<string, Dictionary<SceneObject, SceneObjectChange>> textureWaits = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<SceneObject, int> pendingTextures = new();
	readonly List<string> readyTextures = new();

	/// <summary>
	/// A texture an object draws with; on Borealis.Vulkan loading asynchronously, null while it loads, and the object is applied
	/// with <paramref name="change"/> again once it's read. Held by the world (<see cref="WorldRender.WorldTexture"/>), not
	/// kept for good: an envmap of the sky's cube kept the sky after its map was unloaded.
	/// </summary>
	GpuTexture TextureFor( Texture texture, SceneObject sceneObject, SceneObjectChange change )
	{
		if ( MirrorContent.Gpu is not { AsyncModels: true } gpu || texture is null ) return MirrorContent.Texture( texture );

		// A texture made at run time (a mount's probe atlases) has its name for a path, with no file behind it
		if ( texture.MadeAtRunTime ) return MirrorContent.Texture( texture );

		// A material's texture (the sky's cube an envmap reflects): the material's files read on a worker first, then as
		// before. Made where asked, a map's sky loaded again after it was let go took ~380 ms of the frame the map loaded in
		if ( string.IsNullOrEmpty( texture.ResourcePath ) )
		{
			if ( Sandbox.Texture.MaterialOrigins.TryGetValue( texture, out var origin ) && origin is Sandbox.Texture.MaterialOrigin o && !gpu.MaterialRead( o.Material ) )
			{
				WaitForTexture( o.Material, sceneObject, change );
				return null;
			}

			return MirrorContent.Texture( texture );
		}

		var path = texture.ResourcePath;
		lock ( heldTextures )
		{
			if ( heldTextures.Contains( path ) ) return gpu.HeldTexture( path );
		}

		var loaded = gpu.LoadTextureAsync( path, out var pending, hold: true );
		if ( pending )
		{
			WaitForTexture( path, sceneObject, change );
		}
		else if ( loaded is not null )
		{
			lock ( heldTextures ) heldTextures.Add( path );
		}

		return loaded;
	}

	// An object written again with the change once the file at the path (a texture's, or a material's) has been read
	void WaitForTexture( string path, SceneObject sceneObject, SceneObjectChange change )
	{
		if ( !textureWaits.TryGetValue( path, out var waiting ) ) textureWaits[path] = waiting = new();
		if ( waiting.TryGetValue( sceneObject, out var existing ) ) waiting[sceneObject] = existing | change;
		else
		{
			waiting.Add( sceneObject, change );
			pendingTextures[sceneObject] = pendingTextures.GetValueOrDefault( sceneObject ) + 1;
		}
	}

	/// <summary>Whether an object waits for a texture (<see cref="TextureFor"/>).</summary>
	bool TexturesWaiting( SceneObject sceneObject ) => pendingTextures.ContainsKey( sceneObject );

	/// <summary>
	/// Queue what waits for a model that has finished loading in the background: an object drawing it is asked for its model
	/// again, an aggregate made again. One whose model still can't be made this frame waits again.
	/// </summary>
	void CheckLoaded()
	{
		if ( MirrorContent.Gpu is not { } gpu ) return;
		MirrorContent.DropUntakenReads();

		// Texture decode can finish before its GPU upload has budget; rewriting re-registers pending paths.
		foreach ( var (path, _) in textureWaits )
			if ( gpu.TextureRead( path ) && gpu.MaterialReadDone( path ) ) readyTextures.Add( path );

		foreach ( var path in readyTextures )
		{
			textureWaits.Remove( path, out var waiting );
			foreach ( var (sceneObject, change) in waiting )
			{
				int remaining = pendingTextures[sceneObject] - 1;
				if ( remaining == 0 ) pendingTextures.Remove( sceneObject );
				else pendingTextures[sceneObject] = remaining;
				if ( sceneObject.IsValid() ) Later( sceneObject, change );
			}
		}
		readyTextures.Clear();

		if ( loading.Count == 0 ) return;

		foreach ( var model in loading )
		{
			if ( !model.IsValid() || MirrorContent.MeshRead( model, gpu ) ) loaded.Add( model );
		}

		if ( loaded.Count == 0 ) return;
		loading.ExceptWith( loaded );

		foreach ( var model in loaded )
		{
			if ( !modelWaiters.Remove( model, out var waiters ) ) continue;
			foreach ( var sceneObject in waiters ) ApplyAgain( sceneObject );
		}

		foreach ( var sceneObject in remake )
		{
			Remove( sceneObject );
			Made( sceneObject );
		}

		remake.Clear();
		loaded.Clear();
	}

	/// <summary>
	/// After a resource reload (<see cref="Resource.Reloads"/>, editor hot reload or a model compiled again), drop every model
	/// mesh whose model or whose draws' materials reloaded since it was made, with its variants, and queue the objects drawing
	/// them, so this frame makes them again. A mesh holds its materials' blend flags and sort keys, so a material reload counts:
	/// the device's materials take their files again first (<see cref="MirrorContent.ReloadMaterials"/>), and a mesh whose
	/// draws' materials changed since it was made (<see cref="RenderMesh.MaterialsChanged"/>) is stale.
	/// </summary>
	void CheckReloads()
	{
		// A model whose file wasn't there goes from the cache once the miss it was cached under is over (read since by any asker,
		// the content changed, or its wait is over), rather than waiting out the idle sweep
		if ( failedWaiters.Count > 0 && MirrorContent.Gpu is { AsyncModels: true } gpu )
		{
			foreach ( var (model, _) in failedWaiters )
			{
				if ( model.IsProcedural || !models.TryGetValue( model, out var cached ) || cached.Mesh is not null || cached.Dropped ) continue;
				if ( !gpu.MissOver( MirrorContent.FilePath( model ), cached.Miss ) ) continue;
				Drop( cached );
				retryFailed.Add( model );
			}
		}

		// Failures that went whatever reloaded: only what waited for them is applied again
		if ( retryFailed.Count > 0 )
		{
			foreach ( var model in retryFailed )
			{
				if ( !failedWaiters.Remove( model, out var waiters ) ) continue;
				foreach ( var sceneObject in waiters ) ApplyAgain( sceneObject );
			}

			retryFailed.Clear();
			foreach ( var sceneObject in remake )
			{
				Remove( sceneObject );
				Made( sceneObject );
			}

			remake.Clear();
		}

		var reloads = Resource.Reloads;
		if ( reloads == seenReloads ) return;
		seenReloads = reloads;
		MirrorContent.ReloadMaterials();

		foreach ( var (_, cached) in models )
		{
			if ( IsStale( cached ) ) stale.Add( cached );
		}

		if ( stale.Count == 0 ) return;

		foreach ( var cached in stale )
		{
			if ( cached.Mesh is null )
			{
				staleFailed.Add( cached.Model );
				failedWaiters.Remove( cached.Model );
			}
			else staleMeshes.Add( cached.Mesh );

			foreach ( var (_, list) in cached.Variants )
			{
				foreach ( var variant in list ) staleMeshes.Add( variant.Mesh );
			}

			Drop( cached );
			reloaded++;
		}

		lock ( source.InternalSceneObjects )
		{
			foreach ( var sceneObject in source.InternalSceneObjects )
				reloadCheck.Add( sceneObject );
		}

		foreach ( var sceneObject in reloadCheck )
		{
			var failed = staleFailed.Count > 0 && sceneObject.IsValid()
				&& staleFailed.Contains( sceneObject is SceneAggregateObject aggregateSource ? aggregateSource.AggregateModel : sceneObject.Model ?? sceneObject.BufferObjectModel );
			switch ( Find( sceneObject ) )
			{
				case MeshObject mesh when mesh.Mesh is { } drawn ? staleMeshes.Contains( drawn ) : failed:
					Later( sceneObject, SceneObjectChange.Model );
					break;

				case InstancedMeshObject instanced when instanced.Mesh is { } drawn ? staleMeshes.Contains( drawn ) : failed:
					Later( sceneObject, SceneObjectChange.Model );
					break;

				// An aggregate's mesh is fixed when it's made: make it again
				case AggregateObject aggregate when staleMeshes.Contains( aggregate.Mesh ):
					remake.Add( sceneObject );
					break;

				case null when failed && sceneObject.OwnsRenderObject && undrawn.Contains( sceneObject ):
					remake.Add( sceneObject );
					break;
			}
		}

		reloadCheck.Clear();

		foreach ( var sceneObject in remake )
		{
			Remove( sceneObject );
			Made( sceneObject );
		}

		stale.Clear();
		staleMeshes.Clear();
		staleFailed.Clear();
		remake.Clear();
	}

	/// <summary>
	/// Whether a model's mesh is out of date: its model reloaded, or a material its mesh or a variant of it draws changed since
	/// that was made, which may move its draws to another pass.
	/// </summary>
	static bool IsStale( CachedModel cached )
	{
		if ( cached.Revision != cached.Model.Revision ) return true;
		if ( cached.Mesh is { MaterialsChanged: true } ) return true;
		foreach ( var (_, list) in cached.Variants )
		{
			foreach ( var variant in list )
			{
				if ( variant.Mesh is { MaterialsChanged: true } ) return true;
			}
		}

		return false;
	}
}
