using Borealis.Backend;
using System.Runtime.CompilerServices;
using Borealis.Source2.Models;
using System.Runtime.InteropServices;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// An engine resource as what a world draws with on the Borealis.Vulkan device Borealis renders on
/// (<see cref="RenderHost.Device"/>): the compiled file Borealis.Source2 reads by the resource's path.
/// What was made at run time (procedural models, materials and textures made in code) and attributes have no file: models
/// made at run time are read back from Source 2 (see <see cref="RuntimeMesh"/>), attributes come from their managed copy
/// (<see cref="ObjectParameters"/>), and the rest are null. Without a Borealis.Vulkan device everything is null.
/// </summary>
internal static class MirrorContent
{
	/// <summary>The Borealis.Vulkan device Borealis renders on, or null in a process drawing on Source 2's.</summary>
	public static BackendDevice Gpu => RenderHost.Current?.Device as BackendDevice;

	/// <summary>A model's mesh, every mesh group in it (an object's draws hide those it doesn't draw).</summary>
	public static RenderMesh Mesh( Model model ) => Mesh( model, out _ );

	/// <summary>
	/// A model's mesh; loading asynchronously (<see cref="BackendDevice.AsyncModels"/>) null with <paramref name="pending"/>
	/// set while it loads.
	/// </summary>
	public static RenderMesh Mesh( Model model, out bool pending ) => Mesh( model, out pending, pin: true );

	/// <summary>
	/// <see cref="Mesh(Model, out bool)"/>; without <paramref name="pin"/> a model loaded from its file is held by the caller
	/// (<see cref="BackendDevice.HoldModel"/>) and freed a while after the last holder lets it go.
	/// </summary>
	public static RenderMesh Mesh( Model model, out bool pending, bool pin )
	{
		pending = false;
		if ( Gpu is not { } gpu ) return null;

		if ( model is { IsProcedural: true } ) return RuntimeMesh( model, gpu, out pending );
		var path = FilePath( model );
		if ( string.IsNullOrEmpty( path ) ) return null;
		if ( !gpu.AsyncModels ) return gpu.LoadModel( path, ulong.MaxValue );

		// A model reloaded since (Resource.Revision): what the device made of the file before is forgotten once, for every asker
		return gpu.LoadModelAsyncAt( path, ulong.MaxValue, out pending, pin, model, model.Revision, model.ResourcePath );
	}

	/// <summary>What native draws for a model that isn't there (<c>models/dev/error.vmdl</c>).</summary>
	internal const string ErrorModel = "models/dev/error.vmdl";

	/// <summary>
	/// The compiled model a model file draws as: its own, or the error model for one that isn't there or failed to load, as
	/// native's resource system binds it.
	/// </summary>
	internal static string FilePath( Model model )
	{
		var path = model?.ResourcePath;
		if ( string.IsNullOrEmpty( path ) ) return path;
		return !model.native.IsNull && model.native.IsError() ? ErrorModel : path;
	}

	static readonly ConditionalWeakTable<Model, RuntimeModel> runtimeMeshes = new();
	static readonly ConditionalWeakTable<Model, System.Threading.Tasks.Task<ModelFile>> runtimeReads = new();

	// Run-time reads in the order they started, to drop one nothing has made a mesh of (DropUntakenReads)
	static readonly Queue<(WeakReference<Model> Model, System.Threading.Tasks.Task<ModelFile> Read, long Started)> readOrder = new();

	/// <summary>How long a finished run-time read is kept for an object to make its mesh before it's let go.</summary>
	const double UntakenReadSeconds = 10;

	/// <summary>
	/// Let go of run-time reads that finished a while ago with nothing making a mesh of them: the object that asked was
	/// removed or hidden first, and the read's copy of the model's buffers would stay with the model (S&amp;Miner's mine
	/// chunks kept 9,000 of them). Asked again, the model is read again. Cheap when there's nothing to drop.
	/// </summary>
	internal static void DropUntakenReads()
	{
		lock ( readOrder )
		{
			var now = System.Diagnostics.Stopwatch.GetTimestamp();
			while ( readOrder.TryPeek( out var oldest ) && System.Diagnostics.Stopwatch.GetElapsedTime( oldest.Started, now ).TotalSeconds > UntakenReadSeconds )
			{
				readOrder.Dequeue();
				if ( !oldest.Model.TryGetTarget( out var model ) || !runtimeReads.TryGetValue( model, out var read ) || !ReferenceEquals( read, oldest.Read ) ) continue;

				// Still reading: looked at again later
				if ( !read.IsCompleted ) readOrder.Enqueue( (oldest.Model, read, now) );
				else runtimeReads.Remove( model );
			}
		}
	}
	static readonly System.Collections.Concurrent.ConcurrentQueue<BackendModel> freedModels = new();

	/// <summary>
	/// A model made at run time (no file to read): snapshots the builder's buffers, or reads buffers from native for
	/// other procedural models. Both paths use native model metadata and omit physics.
	/// It uses the model's live materials where possible and is drawn whole (no generated levels: its vertices may be what
	/// a vertex stage places, a water surface's clipmap cells). With <see cref="BackendDevice.AsyncModels"/>, the read is
	/// on a worker, and the mesh is made within the frame's load budget, null with <paramref name="pending"/> set until then.
	/// Its buffers are freed once the engine's model is gone.
	/// </summary>
	static RenderMesh RuntimeMesh( Model model, BackendDevice gpu, out bool pending )
	{
		pending = false;
		while ( freedModels.TryDequeue( out var freed ) ) freed.Free();
		if ( runtimeMeshes.TryGetValue( model, out var known ) )
		{
			// It couldn't be read: not again
			if ( known.Mesh is null ) return null;

			// Freed after no world held it for a while (BackendDevice.TrackModel): made again
			if ( known.Mesh.Geometry is not BackendModel { Freed: true } ) return known.Mesh;
			runtimeMeshes.Remove( model );
		}

		// Destroyed (a tool's buffer object model goes with its object while a change of an object drawing it still waits):
		// nothing left to save, so nothing to draw, rather than the whole view's prepare throwing
		if ( model.native.IsNull ) return null;

		// Every mesh: a model built in code has no default mesh groups (native draws them all)
		RenderMesh mesh;
		if ( gpu.AsyncModels )
		{
			var read = runtimeReads.TryGetValue( model, out var waiting ) ? waiting : StartRuntimeRead( model, gpu );
			mesh = gpu.MakeModel( read, model, CreateRuntimeMesh, out pending );
			if ( pending ) return null;
			runtimeReads.Remove( model );
			if ( mesh is null && read.Exception?.GetBaseException() is { } e ) Log.Warning( e, $"Couldn't read run-time model {model.Name}: {e.Message}" );
		}
		else mesh = CreateRuntimeMesh( gpu, model.ReadRenderModel( gpu.Content.TryRead ), model );

		if ( mesh is not null ) mesh = WithOwnMaterials( model, mesh );
		runtimeMeshes.AddOrUpdate( model, new RuntimeModel( mesh ) );
		if ( mesh is not null ) gpu.TrackModel( mesh );
		return mesh;
	}

	// Keep the factory closure on the cache-miss path.
	static System.Threading.Tasks.Task<ModelFile> StartRuntimeRead( Model model, BackendDevice gpu )
	{
		return runtimeReads.GetValue( model, m =>
		{
			var weak = new WeakReference<Model>( m );
			var started = gpu.ReadModelAsync( external => weak.TryGetTarget( out var alive ) && !alive.native.IsNull ? alive.ReadRenderModel( external ) : null,
				SceneObject.ModelDraws.For( m ).Draws, static ( draws, mesh, draw ) => RuntimeDrawSource( draws, mesh, draw ) is not null );
			lock ( readOrder ) readOrder.Enqueue( (weak, started, System.Diagnostics.Stopwatch.GetTimestamp()) );
			return started;
		} );
	}

	static RenderMesh CreateRuntimeMesh( BackendDevice gpu, ModelFile file, Model model )
		=> BackendModel.Create( gpu, file, ulong.MaxValue, materialGroup: 0, drawFastPath: true, generateLevels: false,
			SceneObject.ModelDraws.For( model ).Draws, RuntimeDrawMaterial );

	static GpuMaterial RuntimeDrawMaterial( SceneObject.ModelDraws.Draw[] draws, int mesh, int drawCall )
		=> Material( RuntimeDrawSource( draws, mesh, drawCall ) );

	static Material RuntimeDrawSource( SceneObject.ModelDraws.Draw[] draws, int mesh, int drawCall )
	{
		// Native draw ordinals restart per mesh; names are not unique for materials made in code.
		int lo = 0, hi = draws.Length;
		while ( lo < hi )
		{
			int mid = lo + (hi - lo) / 2;
			ref readonly var draw = ref draws[mid];
			if ( draw.Mesh == mesh && draw.DrawCall == drawCall )
				return draw.Material?.MadeFromShader is not null ? draw.Material : null;
			if ( draw.Mesh < mesh || (draw.Mesh == mesh && draw.DrawCall < drawCall) ) lo = mid + 1;
			else hi = mid;
		}
		return null;
	}

	/// <summary>
	/// A run-time model's mesh drawing the materials its model has rather than the ones its saved form names by path: a
	/// material made in code (a mount's map surfaces, <c>Material.Create</c> with a name) has no file there, so by path it
	/// draws as the error material. What draws the mesh as it is (an aggregate's fragments) gets them too; an object's own
	/// draw states apply over them as for any model.
	/// </summary>
	static RenderMesh WithOwnMaterials( Model model, RenderMesh mesh )
	{
		var baseDraws = new Dictionary<(int, int), RenderMesh.Draw>();
		foreach ( var draw in mesh.Draws ) baseDraws[(draw.Mesh, draw.DrawCall)] = draw;

		var states = new List<RenderMesh.DrawState>();
		foreach ( var draw in SceneObject.ModelDraws.For( model ).Draws )
		{
			if ( !baseDraws.TryGetValue( (draw.Mesh, draw.DrawCall), out var drawn ) || Material( draw.Material ) is not { } material ) continue;
			var translucent = RenderMesh.IsTranslucent( material );
			var fastPath = drawn.ShadowFastPath && material.ShadowFastPath && !translucent && !RenderMesh.IsAlphaTest( material );
			states.Add( new RenderMesh.DrawState( draw.Mesh, draw.DrawCall, material, true, translucent, fastPath, drawn.Lightmapped ) );
		}

		return mesh.WithDraws( CollectionsMarshal.AsSpan( states ) );
	}

	/// <summary>Whether a model loading asynchronously (<see cref="Mesh(Model, out bool)"/>) has been read, so asking again can make it.</summary>
	public static bool MeshRead( Model model, BackendDevice gpu ) => model is { IsProcedural: true }
		? !runtimeReads.TryGetValue( model, out var read ) || read.IsCompleted
		: !gpu.ModelReading( FilePath( model ) );

	/// <summary>A run-time model's mesh, which frees its geometry after the engine's model is collected.</summary>
	sealed class RuntimeModel( RenderMesh mesh )
	{
		public RenderMesh Mesh { get; } = mesh;

		~RuntimeModel()
		{
			if ( Mesh?.Geometry is BackendModel geometry ) freedModels.Enqueue( geometry );
		}
	}

	// Materials whose files reloaded (Sandbox.Material.Reloaded) since ReloadMaterials last ran, by path
	static readonly HashSet<string> reloadedMaterials = new( StringComparer.OrdinalIgnoreCase );

	// The compiled files the engine loaded for materials (Sandbox.Material.FileLoaded) since then, by path, under reloadedMaterials' lock
	static readonly Dictionary<string, byte[]> loadedMaterials = new( StringComparer.OrdinalIgnoreCase );

	static MirrorContent()
	{
		Sandbox.Material.Reloaded += Reloaded;
		Sandbox.Material.FileLoaded += FileLoaded;
	}

	static void FileLoaded( ReadOnlySpan<byte> file, Sandbox.Material material )
	{
		if ( Gpu is null || material?.FilePath is not { Length: > 0 } path ) return;
		lock ( reloadedMaterials ) loadedMaterials[path] = file.ToArray();
	}

	static void Reloaded( Sandbox.Material material )
	{
		if ( material?.FilePath is not { Length: > 0 } path ) return;
		lock ( reloadedMaterials ) reloadedMaterials.Add( path );
	}

	/// <summary>
	/// The device's copies of the materials whose files reloaded since this last ran take their files again
	/// (<see cref="BackendDevice.ReloadMaterial(string, byte[])"/>), as the engine loaded them where it told us
	/// (<see cref="FileLoaded"/>: the material editor's in-memory compile of unsaved edits, which isn't on disk), which moves
	/// their <see cref="GpuMaterial.ChangedAt"/> on, so the meshes and objects drawing them are classified again. Between
	/// frames, at a world's sync, before it looks for stale meshes. Files loaded without a reload (a first load) are dropped.
	/// </summary>
	public static void ReloadMaterials()
	{
		if ( Gpu is not { } gpu ) return;
		(string Path, byte[] Compiled)[] reloaded;
		lock ( reloadedMaterials )
		{
			if ( reloadedMaterials.Count == 0 && loadedMaterials.Count == 0 ) return;
			reloaded = new (string, byte[])[reloadedMaterials.Count];
			var next = 0;
			foreach ( var path in reloadedMaterials ) reloaded[next++] = (path, loadedMaterials.GetValueOrDefault( path ));
			reloadedMaterials.Clear();
			loadedMaterials.Clear();
		}

		// Outside the lock: keeping a texture loads it again, which may reload other materials
		var engine = RenderBackend.Default as BorealisVulkanRenderBackend;
		foreach ( var (path, compiled) in reloaded )
		{
			// An in-memory compile's textures are compiled in memory too: the device reads them as files
			if ( engine is not null && compiled is not null && gpu.LoadedMaterial( path ) is not null && BackendDevice.ReadMaterial( compiled ) is { } file )
			{
				foreach ( var texture in file.Textures.Values ) engine.KeepInMemoryFile( texture );
			}

			gpu.ReloadMaterial( path, compiled );
		}
	}

	/// <summary>What a device material followed from native (<see cref="FollowNativeValues"/>) was last seen holding.</summary>
	sealed class NativeValues
	{
		/// <summary>The file the device material was last taken from, and its numeric parameters' names.</summary>
		public Borealis.Source2.Materials.MaterialFile File;
		public string[] Names = [];

		/// <summary>Each parameter's value as native held it when last seen (as the file has it, until it changes).</summary>
		public readonly Dictionary<string, Vector4> Seen = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>The parameters set on the device material from native since it was last taken from its file.</summary>
		public readonly HashSet<string> Set = new( StringComparer.OrdinalIgnoreCase );
	}

	static readonly ConditionalWeakTable<GpuMaterial, NativeValues> nativeValues = new();

	/// <summary>
	/// A file's material as a native tool edits it in place: the material editor sets each value it edits on the loaded
	/// material (<c>IMaterialSystem2</c>) and compiles nothing, so the device's copy, if it has loaded one, takes the numeric
	/// values native holds that changed since it last looked. A texture or feature edit is an in-memory compile, which reloads
	/// the material (<see cref="ReloadMaterials"/>). Main thread.
	/// </summary>
	public static void FollowNativeValues( Sandbox.Material material )
	{
		if ( Gpu is not { } gpu || material is null || !material.IsValid || material.ChangedInCode || material.FilePath is not { Length: > 0 } path ) return;
		var held = gpu.LoadedMaterial( path );
		var file = held switch { ConvertedMaterial converted => converted.File, BackendMaterial own => own.File, _ => null };
		if ( file is null ) return;

		var values = nativeValues.GetOrCreateValue( held );
		if ( !ReferenceEquals( values.File, file ) )
		{
			// Taken from its file again: it holds the file's values, but one set from native that a .shader material keeps over
			// its file is set from native again
			values.File = file;
			values.Seen.Clear();
			var names = new List<string>();
			foreach ( var (name, value) in file.Floats ) Seen( name, new Vector4( value ) );
			foreach ( var (name, value) in file.Vectors )
			{
				if ( value.Length == 4 ) Seen( name, new Vector4( value[0], value[1], value[2], value[3] ) );
			}
			foreach ( var (name, value) in file.Ints )
			{
				// A feature changes the shader's variant: an edit of one compiles
				if ( !name.StartsWith( "F_", StringComparison.Ordinal ) ) Seen( name, new Vector4( value ) );
			}

			foreach ( var name in values.Set ) values.Seen.Remove( name );
			values.Set.Clear();
			values.Names = [.. names];

			void Seen( string name, Vector4 value )
			{
				names.Add( name );
				values.Seen[name] = value;
			}
		}

		Span<float> components = stackalloc float[4];
		foreach ( var name in values.Names )
		{
			var value = material.native.GetVector4( name );
			if ( values.Seen.TryGetValue( name, out var seen ) && seen == value ) continue;

			values.Seen[name] = value;
			values.Set.Add( name );
			(components[0], components[1], components[2], components[3]) = (value.x, value.y, value.z, value.w);
			gpu.SetValueOnMaterial( held, name, components );
		}
	}

	/// <summary>
	/// A material as its compiled file (a copy's being its original's), or as its shader for one made in code
	/// (<see cref="Sandbox.Material.MadeFromShader"/>, which needn't have a name), on the shader code gave it if it did
	/// (<see cref="Sandbox.Material.ShaderSetInCode"/>: a copy of a file's material switched to glass is the file's values on
	/// glass), with what code set on it over that: its values and textures (<see cref="Sandbox.Material.SetInCode"/>: a
	/// screen's render target a game sets on its copy of the screen material) and features
	/// (<see cref="Sandbox.Material.FeaturesSetInCode"/>: foliage made in code that alpha tests), which follows later sets
	/// (<see cref="Follow"/>). A shader set again makes it again: what's asked for it from then on is the new one.
	/// </summary>
	public static GpuMaterial Material( Material material )
	{
		if ( Gpu is not { } gpu || material is null ) return null;

		var path = material.FilePath;
		var madeFrom = material.MadeFromShader;
		if ( string.IsNullOrEmpty( path ) && madeFrom is null ) return null;
		if ( !material.ChangedInCode ) return gpu.LoadMaterial( path );

		var made = setMaterials.GetOrCreateValue( material );
		lock ( made )
		{
			if ( made.Material is null || made.ShaderVersion != material.ShaderVersion )
			{
				Sandbox.Material.SetInCodeChanged ??= Follow;
				var (values, textures) = Lower( material.SetInCode );
				var shader = material.ShaderSetInCode;

				// The one made at the shader before was this material's alone: given back, freed at the next frame's start
				var replaced = made.Owned;

				// Made in code from a shader: the shader's defaults, its textures native's (their defaults, or the error texture),
				// then what's set
				if ( madeFrom is not null )
				{
					made.Material = gpu.CreateRawMaterial( string.IsNullOrEmpty( path ) ? material.Name ?? madeFrom : path, ShaderPath( shader ?? madeFrom ) );
					gpu.SetOnMaterial( made.Material, values, textures );
				}
				else made.Material = gpu.LoadMaterial( path, values, textures, $"{path} (set in code)", shader is null ? null : ShaderPath( shader ) );

				gpu.SetFeaturesOnMaterial( made.Material, material.FeaturesSetInCode );

				made.ShaderVersion = material.ShaderVersion;
				made.Version = material.SetInCodeVersion;
				// Ints exactly into a surface's int fields, over the floats of them the values gave
				if ( material.SetInCode is { } ints )
				{
					foreach ( var (name, value) in ints )
					{
						if ( value is int i ) gpu.SetIntOnMaterial( made.Material, name, i );
					}
				}

				made.Took( material.SetInCode );
				made.Features = material.FeaturesSetInCode;
				made.Owned = new OwnedMaterial( gpu, made.Material );
				replaced?.Release();
			}

			return made.Material;
		}
	}

	/// <summary>A shader as a material names it (<c>complex.shader</c>, or with its folder), as its compiled file's path.</summary>
	static string ShaderPath( string shader )
	{
		shader = shader.Replace( '\\', '/' );
		if ( shader.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) shader = shader[..^2];
		if ( !shader.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ) shader += ".shader";
		return shader.Contains( '/' ) ? shader : $"shaders/{shader}";
	}

	/// <summary>
	/// A material whose values or features set in code changed: its copy here takes them, if it has one. Code that sets a
	/// material's values every frame (a weapon's glow) changes one or two values a frame: only values that changed are set,
	/// textures are set again (what one resolves to can change), and features only when they changed (each change replaces
	/// <see cref="Sandbox.Material.FeaturesSetInCode"/> whole), so following it allocates nothing.
	/// </summary>
	static void Follow( Sandbox.Material material )
	{
		if ( Gpu is not { } gpu || !setMaterials.TryGetValue( material, out var made ) ) return;

		lock ( made )
		{
			if ( made.Material is null || made.Version == material.SetInCodeVersion ) return;

			var set = material.SetInCode;
			if ( set is Dictionary<string, object> own )
			{
				foreach ( var (name, value) in own ) FollowOne( gpu, made, name, value );
			}
			else if ( set is not null )
			{
				foreach ( var (name, value) in set ) FollowOne( gpu, made, name, value );
			}

			// A texture code cleared (Material.Set( name, null )): the material's own back on this very material, which draws
			// already hold; one that can't is made again on its next ask
			if ( made.Textures.Count > 0 )
			{
				List<string> gone = null;
				foreach ( var name in made.Textures )
				{
					if ( set is null || !set.TryGetValue( name, out var still ) || still is not Sandbox.Texture ) (gone ??= []).Add( name );
				}

				foreach ( var name in gone ?? [] )
				{
					made.Textures.Remove( name );
					if ( !gpu.ResetTextureOnMaterial( made.Material, name ) ) made.Material = null;
				}

				if ( made.Material is null ) return;
			}

			if ( !ReferenceEquals( made.Features, material.FeaturesSetInCode ) ) gpu.SetFeaturesOnMaterial( made.Material, material.FeaturesSetInCode );

			made.Features = material.FeaturesSetInCode;
			made.Version = material.SetInCodeVersion;
		}
	}

	/// <summary>One value or texture set in code on a material's copy (<see cref="Follow"/>): a value only when it changed.</summary>
	static void FollowOne( BackendDevice gpu, SetMaterial made, string name, object value )
	{
		if ( value is Vector4 v )
		{
			if ( made.Values.TryGetValue( name, out var old ) && old == v ) return;
			gpu.SetValueOnMaterial( made.Material, name, [v.x, v.y, v.z, v.w] );
			made.Values[name] = v;
		}
		else if ( value is int i )
		{
			if ( made.Ints.TryGetValue( name, out var was ) && was == i ) return;
			gpu.SetIntOnMaterial( made.Material, name, i );
			made.Ints[name] = i;
		}
		else if ( value is Sandbox.Texture t && Texture( t ) is { } texture )
		{
			gpu.SetTextureOnMaterial( made.Material, name, texture );
			made.Textures.Add( name );
		}
	}

	/// <summary>Values set in code as shader variables: vectors, and textures Borealis.Vulkan has.</summary>
	static (Dictionary<string, float[]> Values, Dictionary<string, GpuTexture> Textures) Lower( IReadOnlyDictionary<string, object> set )
	{
		var values = new Dictionary<string, float[]>( StringComparer.OrdinalIgnoreCase );
		var textures = new Dictionary<string, GpuTexture>( StringComparer.OrdinalIgnoreCase );
		if ( set is null ) return (values, textures);
		foreach ( var (name, value) in set )
		{
			if ( value is Vector4 v ) values[name] = [v.x, v.y, v.z, v.w];
			else if ( value is int i ) values[name] = [i, 0, 0, 0];
			else if ( value is Sandbox.Texture t && Texture( t ) is { } texture ) textures[name] = texture;
		}

		return (values, textures);
	}

	sealed class SetMaterial
	{
		public GpuMaterial Material;

		/// <summary>
		/// <see cref="Material"/>, made for this material alone: given back when a shader set makes it again, or once the
		/// material (and so this) is collected. What borrows it (the engine drawer's backing) leaves it to this.
		/// </summary>
		public OwnedMaterial Owned;

		public int Version;

		/// <summary>The material's <see cref="Sandbox.Material.ShaderVersion"/> it was made at: a shader set since makes it again.</summary>
		public int ShaderVersion;

		/// <summary>
		/// The values set in code it last took (<see cref="Follow"/>), its own: the material changes a value set again in place,
		/// so its set can't say what was taken before.
		/// </summary>
		public readonly Dictionary<string, Vector4> Values = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>The features set in code it last took.</summary>
		public IReadOnlyDictionary<string, int> Features;

		/// <summary>The ints set in code it last took, as <see cref="Values"/>.</summary>
		public readonly Dictionary<string, int> Ints = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>The textures set in code it holds: one gone from the set is put back (<see cref="Follow"/>).</summary>
		public readonly HashSet<string> Textures = new( StringComparer.OrdinalIgnoreCase );

		public void Took( IReadOnlyDictionary<string, object> set )
		{
			Values.Clear();
			Ints.Clear();
			Textures.Clear();
			if ( set is null ) return;
			foreach ( var (name, value) in set )
			{
				if ( value is Vector4 v ) Values[name] = v;
				else if ( value is int i ) Ints[name] = i;
				else if ( value is Sandbox.Texture ) Textures.Add( name );
			}
		}
	}

	static readonly ConditionalWeakTable<Sandbox.Material, SetMaterial> setMaterials = new();

	public static GpuTexture Texture( Texture texture )
	{
		if ( Gpu is not { } gpu || texture is null ) return null;

		// A view rendered for it on this device (a water body's refraction) drew into Borealis's own texture (a render
		// target's path is its name, with no file behind it)
		if ( texture.DrawnByView && captures.TryGetValue( texture, out var capture ) && capture.Texture is { IsValid: true } drawn && !capture.Owned ) return drawn;

		// A cube made at run time for compute to write (a realtime probe's) is what cube captures draw into
		if ( IsCaptureCube( texture ) ) return CaptureCube( texture );

		// A render target (a screen a game draws into) or any texture made in code (a voxel atlas array a game fills layer by
		// layer) is the engine's copy on the device: its path is only its name
		var engine = RenderBackend.Default as BorealisVulkanRenderBackend;
		if ( engine is not null && texture.IsValid && (texture.IsRenderTarget || texture.MadeAtRunTime) ) return engine.BorealisViewOf( texture );

		var path = texture.ResourcePath;
		if ( !string.IsNullOrEmpty( path ) ) return gpu.LoadTexture( path );

		// A material's texture (a sky's cubemap for fog and sky lighting) is the material's, read by its path: through a view,
		// which holds it from the device while what takes it (another material) does, however its own material lets it go
		if ( Sandbox.Texture.MaterialOrigins.TryGetValue( texture, out var origin ) && origin is Sandbox.Texture.MaterialOrigin o )
			return engine is not null ? engine.BorealisViewOf( texture ) : gpu.LoadedMaterialTexture( o.Material, o.Parameter );

		// Any other texture with no file (an engine texture of any shape) is the engine's copy on the device
		return engine is not null && texture.IsValid ? engine.BorealisViewOf( texture ) : null;
	}

	sealed class Capture
	{
		public GpuTexture Texture;

		public HashSet<SceneCubemap> WaitingProbes;
		/// <summary>Whether <see cref="Texture"/> is this capture's own (a cube's), freed once the engine texture is gone.</summary>
		public bool Owned;

		/// <summary>Whether a probe reflects it (<see cref="CaptureForProbe"/>): its cube is made in <see cref="CubeCapture.CompactFormat"/>.</summary>
		public bool Probe;

		~Capture()
		{
			if ( Owned && Texture is not null ) freedCaptures.Enqueue( Texture );
		}
	}

	static readonly ConditionalWeakTable<Texture, Capture> captures = new();
	static readonly System.Collections.Concurrent.ConcurrentQueue<GpuTexture> freedCaptures = new();

	public static bool HasCollected => !freedCaptures.IsEmpty || !freedModels.IsEmpty
		|| (releasedCaptures.TryPeek( out var released ) && Application.FrameCount - released.Frame >= ReleasedCaptureFrames);

	/// <summary>
	/// Free what the engine's resources took on the device once they were collected (capture cubes, run-time models' buffers),
	/// whether or not anything asks for another: a map's realtime probes' cubes outlived it in the menu.
	/// </summary>
	public static void FreeCollected()
	{
		while ( freedCaptures.TryDequeue( out var freed ) ) freed.Dispose();
		while ( freedModels.TryDequeue( out var model ) ) model.Free();

		var frame = Application.FrameCount;
		while ( releasedCaptures.TryPeek( out var released ) && frame - released.Frame >= ReleasedCaptureFrames )
		{
			releasedCaptures.TryDequeue( out _ );
			released.Texture.Dispose();
		}
	}

	// Keep disposed cubes through real engine frames so worlds can drop the probes that sampled them.
	static readonly System.Collections.Concurrent.ConcurrentQueue<(GpuTexture Texture, ulong Frame)> releasedCaptures = new();
	const int ReleasedCaptureFrames = 3;

	/// <summary>
	/// An engine texture was disposed (a realtime probe's cube, as its component goes): the cube made for it is freed a few
	/// frames on (<see cref="FreeCollected"/>), and a capture asked for it later makes another.
	/// </summary>
	public static void ReleaseCapture( Texture texture )
	{
		if ( texture is null || !captures.TryGetValue( texture, out var capture ) ) return;
		captures.Remove( texture );
		texture.DrawnByView = false;
		lock ( capture )
		{
			if ( capture.Owned && capture.Texture is not null ) releasedCaptures.Enqueue( (capture.Texture, Application.FrameCount) );
			capture.Owned = false;
			capture.Texture = null;
			capture.WaitingProbes = null;
		}
	}

	/// <summary>Whether an engine texture is a cube made at run time for compute to write (a realtime probe's), which <see cref="CaptureCube"/> captures into.</summary>
	public static bool IsCaptureCube( Texture texture ) => texture is not null && texture.Depth == 6 && texture.UAVAccess;

	/// <summary>Read a realtime cube or subscribe the probe to this exact texture's first allocation.</summary>
	public static GpuTexture CaptureForProbe( Texture texture, SceneCubemap probe )
	{
		var capture = captures.GetOrCreateValue( texture );
		lock ( capture )
		{
			capture.Probe = true;
			if ( capture.Owned && capture.Texture is { IsValid: true } made ) return made;
			(capture.WaitingProbes ??= []).Add( probe );
			return null;
		}
	}

	public static void StopWaitingForCube( Texture texture, SceneCubemap probe )
	{
		if ( !captures.TryGetValue( texture, out var capture ) ) return;
		lock ( capture ) capture.WaitingProbes?.Remove( probe );
	}

	/// <summary>
	/// The Borealis.Vulkan cube that cube captures of <paramref name="texture"/> (an engine cube made at run time, a realtime
	/// probe's) draw into, and that what reads the engine texture reads: made the first time either asks, as the engine made
	/// it (size, format, mips), black until captured, and made again if the engine texture's shape changes. Null without a
	/// device, or for a texture that isn't a square cube in a format Borealis.Vulkan has. An RGBA16F cube a probe reflects
	/// (<see cref="CaptureForProbe"/>, before its first capture) is made in <see cref="CubeCapture.CompactFormat"/>; others (a
	/// bake's, which is read back and saved; one a game's compute writes) in the engine's format.
	/// </summary>
	public static GpuTexture CaptureCube( Texture texture )
	{
		if ( Gpu is not { } gpu || texture is null || texture.Depth != 6 || texture.Width != texture.Height || texture.Width < 1 ) return null;

		var format = Source2Formats.From( texture.ImageFormat );
		var mips = Math.Max( texture.Mips, 1 );
		var capture = captures.GetOrCreateValue( texture );
		lock ( capture )
		{
			if ( capture.Owned && capture.Texture is { IsValid: true, IsCube: true } made && made.Width == texture.Width && made.Mips == mips
				&& (made.Format == format || format == TextureFormat.RGBA16161616F && made.Format == TextureFormat.R11G11B10F) ) return made;
			if ( format == TextureFormat.Unknown ) return null;
			if ( capture.Probe && format == TextureFormat.RGBA16161616F ) format = CubeCapture.CompactFormat( gpu );

			if ( capture.Owned ) capture.Texture?.Dispose();
			var cube = gpu.CreateTexture( new TextureDesc
			{
				Width = texture.Width,
				Height = texture.Height,
				Depth = 1,
				Format = format,
				Samples = 1,
				Mips = mips,
				Cube = true,
				RenderTarget = true,
				// Captures filter into an RGBA16F cube in place, and into a compact one through a work cube of their own (CubeCapture)
				Storage = format != TextureFormat.R11G11B10F,
			}, $"Cube capture {texture.Width}px" );
			gpu.Clear( cube, Color.Transparent );
			capture.Texture = cube;
			capture.Owned = true;
			if ( capture.WaitingProbes is { } waiting )
			{
				foreach ( var probe in waiting ) probe.World?.Render?.Later( probe, SceneObjectChange.Settings );
				capture.WaitingProbes = null;
			}
			return cube;
		}
	}

	/// <summary>
	/// Note that a view rendered for <paramref name="texture"/> (an engine render target a command list's view asked for) drew
	/// into <paramref name="drawn"/>, a texture of Borealis's: what Borealis's draws read for the engine texture from then on.
	/// </summary>
	public static void SetCapture( Texture texture, GpuTexture drawn )
	{
		var capture = captures.GetOrCreateValue( texture );
		var changed = !ReferenceEquals( capture.Texture, drawn );
		capture.Texture = drawn;
		texture.MarkDrawnByView( changed );
	}

	/// <summary>
	/// What the engine's drawing on <paramref name="backend"/> reads for <paramref name="texture"/> when Borealis renders into
	/// it on the same device (<c>BorealisVulkanRenderBackend.RenderedInto</c>): a realtime probe's cube's capture
	/// (<see cref="CaptureCube"/>), or what a view drew for a render target (<see cref="ViewCapture"/>). Null otherwise.
	/// </summary>
	public static GpuTexture RenderedInto( BorealisVulkanRenderBackend backend, Texture texture )
	{
		if ( Gpu is null || Gpu != backend.Services ) return null;
		return IsCaptureCube( texture ) ? CaptureCube( texture ) : ViewCapture( texture );
	}

	/// <summary>
	/// What a view drew for <paramref name="texture"/> (<see cref="SetCapture"/>), for the engine's own draws to read in its place
	/// (<c>BorealisVulkanRenderBackend.RenderedInto</c>): only when it has the engine texture's shape.
	/// </summary>
	public static GpuTexture ViewCapture( Texture texture )
	{
		if ( texture is null || !texture.DrawnByView || !captures.TryGetValue( texture, out var capture ) || capture.Owned ) return null;
		return CaptureMatches( texture, capture.Texture ) ? capture.Texture : null;
	}

	internal static bool CaptureMatches( Texture texture, GpuTexture drawn )
	{
		if ( drawn is not { IsValid: true, IsCube: false, IsArray: false } ) return false;
		if ( drawn.Width != texture.Width || drawn.Height != texture.Height || drawn.Mips != Math.Max( texture.Mips, 1 ) ) return false;
		// The engine backend maps all of its camera stencil formats onto the same device depth format.
		var format = texture.ImageFormat.HasCameraStencil() ? TextureFormat.D32FS8 : Source2Formats.From( texture.ImageFormat );
		return drawn.Samples == Source2Formats.Samples( texture.MultisampleType ) && drawn.Format == format;
	}

	/// <summary>
	/// Set on <paramref name="into"/> what <paramref name="attributes"/> had set after its version was <paramref name="version"/>:
	/// what a command list set meanwhile. Numbers, vectors, matrices, combos, constant buffers and the textures Borealis can read carry over.
	/// </summary>
	public static void SetChanged( ManagedRenderAttributes attributes, int version, ShaderParameters into )
	{
		foreach ( var (token, value) in attributes.ValuesSince( version ) ) Set( into, new StringToken( token ), value );
		foreach ( var (token, value) in attributes.CombosSince( version ) ) into.SetCombo( new StringToken( token ), value );
	}

	/// <summary>
	/// A camera's attributes (<c>SceneCamera.Attributes</c>: what its component and <c>Scene.RenderAttributes</c> set, a game's
	/// time of day among them) as its view's camera attributes, as native's camera renderer gives its view them, kept in
	/// <paramref name="parameters"/> (made the first time) by <see cref="CopyChanged"/>.
	/// </summary>
	public static ShaderParameters CameraParameters( RenderAttributes attributes, ref ShaderParameters parameters, ref int version )
	{
		if ( Gpu is not { } gpu || (attributes?.Shadow ?? attributes?.Managed) is null ) return null;
		if ( parameters is null )
		{
			parameters = gpu.CreateParameters();
			version = NeverCopied;
		}

		CopyChanged( attributes, parameters, ref version );
		return parameters;
	}

	/// <summary>The version to start <see cref="CopyChanged"/> from: before anything was set.</summary>
	public const int NeverCopied = int.MinValue;

	/// <summary>
	/// Keep <paramref name="into"/> holding what <paramref name="attributes"/> (its managed copy, or its managed values) holds:
	/// only what was set since <paramref name="version"/>, or everything again when something went since.
	/// </summary>
	public static void CopyChanged( RenderAttributes attributes, ShaderParameters into, ref int version )
	{
		if ( (attributes?.Shadow ?? attributes?.Managed) is not { } source || source.Version == version ) return;
		if ( source.RemovedAt > version && version != NeverCopied )
		{
			into.Clear();
			version = NeverCopied;
		}

		SetChanged( source, version, into );
		version = source.Version;
	}

	static void Set( ShaderParameters parameters, StringToken name, object value )
	{
		switch ( value )
		{
			case float[] { Length: 1 } f: parameters.Set( name, f[0] ); break;
			case float[] { Length: 2 } f: parameters.Set( name, new Vector2( f[0], f[1] ) ); break;
			case float[] { Length: 3 } f: parameters.Set( name, new Vector3( f[0], f[1], f[2] ) ); break;
			case float[] { Length: 4 } f: parameters.Set( name, new Vector4( f[0], f[1], f[2], f[3] ) ); break;
			case float[] { Length: 16 } f: parameters.Set( name, MemoryMarshal.Read<Matrix>( MemoryMarshal.AsBytes( f.AsSpan() ) ) ); break;
			case ManagedRenderAttributes.TextureValue t when Texture( t.Texture ) is { } texture: parameters.Set( name, texture, t.Mip ); break;
			case Sandbox.GpuBuffer b when Buffer( b ) is { } buffer: parameters.Set( name, buffer ); break;
			// RenderAttributes.SetData: a constant buffer's bytes (a game's per-frame constants on Scene.RenderAttributes)
			case byte[] data: parameters.SetData( name, data ); break;
		}
	}

	/// <summary>
	/// An engine buffer as draws bind it: the engine's copy on the device (<see cref="BorealisVulkanRenderBackend.BufferOf"/>,
	/// which keeps it while the engine's buffer lives), borrowed, so the wrapper never frees it.
	/// </summary>
	public static Borealis.GpuBuffer Buffer( Sandbox.GpuBuffer buffer )
	{
		if ( Gpu is not { } gpu || RenderBackend.Default is not BorealisVulkanRenderBackend engine || buffer is not { IsValid: true } ) return null;

		var handle = engine.BufferOf( buffer );
		if ( borrowedBuffers.TryGetValue( buffer, out var known ) && BackendDevice.Binds( known, handle ) ) return known;

		var wrapped = gpu.BorrowBuffer( handle, buffer.ElementCount, buffer.ElementSize, buffer.DebugName ?? "Engine buffer" );
		borrowedBuffers.AddOrUpdate( buffer, wrapped );
		return wrapped;
	}

	static readonly ConditionalWeakTable<Sandbox.GpuBuffer, Borealis.GpuBuffer> borrowedBuffers = new();

	/// <summary>
	/// An object's attributes as its draws read them: its managed copy (<c>RenderAttributes.Shadow</c>) converted, again only
	/// when it changed. Numbers, vectors, matrices, combos, textures, buffers and constant buffers carry over; samplers
	/// don't yet. Values set again (a time or colour each frame, or all of them after a clear) are written into the same
	/// parameters; a value added or gone, or a combo changed, makes new ones, so the object's draws are made again
	/// (<c>MeshObject.Attributes</c>). Its textures and buffers are found again, as the CPU-driven draws lower them, in a new
	/// frame, after a view took over or replaced a texture's backing (<see cref="Texture.ViewDraws"/>, a capture drawn into a
	/// render target this set holds), or after the engine's backings changed, though no value was set.
	/// </summary>
	public static ShaderParameters ObjectParameters( RenderAttributes attributes )
	{
		if ( Gpu is not { } gpu || attributes?.ManagedValues is not { } shadow ) return null;

		var backings = (Application.FrameCount, Sandbox.Texture.ViewDraws, (RenderBackend.Default as BorealisVulkanRenderBackend)?.BackingsVersion ?? 0);
		var converted = convertedAttributes.GetOrCreateValue( shadow );
		var shape = 0UL;
		if ( converted.Parameters is not null && converted.Version == shadow.Version )
		{
			if ( !converted.Bindings || converted.Backings == backings || RefreshBindings( converted.Parameters, shadow ) )
			{
				converted.Backings = backings;
				return converted.Parameters;
			}
		}
		else if ( converted.Parameters is not null && (shape = Shape( shadow )) == converted.Shape )
		{
			foreach ( var (token, value) in shadow.ValuesSince( converted.Version ) )
			{
				Set( converted.Parameters, new StringToken( token ), value );
				converted.Bindings |= IsBinding( value );
			}

			if ( !converted.Bindings || converted.Backings == backings || RefreshBindings( converted.Parameters, shadow ) )
			{
				converted.Version = shadow.Version;
				converted.Backings = backings;
				return converted.Parameters;
			}
		}

		// New, reshaped, or holding a texture or buffer no longer on the device: new parameters, without what can't be found
		if ( shape == 0 ) shape = Shape( shadow );

		var parameters = gpu.CreateParameters();
		var bindings = false;
		foreach ( var (token, value) in shadow.Values )
		{
			Set( parameters, new StringToken( token ), value );
			bindings |= IsBinding( value );
		}

		foreach ( var (token, value) in shadow.Combos ) parameters.SetCombo( new StringToken( token ), value );
		converted.Parameters = parameters;
		converted.Version = shadow.Version;
		converted.Shape = shape;
		converted.Bindings = bindings;
		converted.Backings = backings;
		return parameters;
	}

	static bool IsBinding( object value ) => value is ManagedRenderAttributes.TextureValue or Sandbox.GpuBuffer;

	/// <summary>
	/// A set's textures and buffers set again in place: what each is on the device now. A queued game draw reading the set
	/// draws first, with what it was queued with. False, changing nothing, when one is no longer on the device (a buffer
	/// disposed): the set is made again without it.
	/// </summary>
	static bool RefreshBindings( ShaderParameters parameters, ManagedRenderAttributes shadow )
	{
		foreach ( var (_, value) in shadow.Values )
		{
			if ( value is ManagedRenderAttributes.TextureValue t && Texture( t.Texture ) is null ) return false;
			if ( value is Sandbox.GpuBuffer b && Buffer( b ) is null ) return false;
		}

		if ( shadow.QueuedRead ) ManagedRenderAttributes.WritingQueued?.Invoke();
		foreach ( var (token, value) in shadow.Values )
		{
			if ( IsBinding( value ) ) Set( parameters, new StringToken( token ), value );
		}

		return true;
	}

	/// <summary>The names a set holds and its combos' values, whatever order they were set in, as a hash.</summary>
	static ulong Shape( ManagedRenderAttributes attributes )
	{
		var shape = (ulong)attributes.ValueCount;
		foreach ( var (token, _) in attributes.Values ) shape += Mix( token );
		foreach ( var (token, value) in attributes.Combos ) shape += Mix( (ulong)token << 32 | (uint)value ) * 3;
		return shape;
	}

	static ulong Mix( ulong x )
	{
		x ^= x >> 33;
		x *= 0xff51afd7ed558ccdUL;
		x ^= x >> 33;
		x *= 0xc4ceb9fe1a85ec53UL;
		return x ^ x >> 33;
	}

	sealed class ConvertedAttributes
	{
		public ShaderParameters Parameters;
		public int Version;

		/// <summary>The <see cref="Shape"/> it was made with.</summary>
		public ulong Shape;

		/// <summary>Whether it holds textures or buffers, and the frame, view draws and engine backings they were found at.</summary>
		public bool Bindings;
		public (ulong Frame, int ViewDraws, int Backings) Backings;
	}

	static readonly ConditionalWeakTable<ManagedRenderAttributes, ConvertedAttributes> convertedAttributes = new();
}
