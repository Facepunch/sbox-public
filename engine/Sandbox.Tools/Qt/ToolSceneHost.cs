using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// <c>IToolSceneHost</c> (src/public/toolscene/itoolscenehost.h): what managed code does for the native tools' scenes, so
/// native tools keep no scene objects of their own. Native asks for the table once per tool module
/// (<c>ManagedHook( "GetToolSceneHost" )</c>) and calls it to add and remove what it draws. Overlays now: each native
/// <c>CToolSceneOverlay</c> (a vertex list, text, axis, grid, frustum, bounding box, hitboxes, point cloud, Hammer's grid)
/// is kept here by world, and the world's views pull its geometry and text each frame
/// (<see cref="ToolSceneViews.ToolOverlays.GatherOverlays(SceneWorld, ToolSceneViews.ToolSelection)"/>). Mesh objects: a
/// native <c>CToolSceneMeshObject</c> is a managed scene object native pushes its state to (<see cref="MeshObjectState"/>)
/// and hands the CPU vertices and indices it draws (<see cref="Mesh"/>), which are copied into <see cref="ToolMeshes"/>;
/// views draw them as models or tool lines. Model objects: a native
/// <c>CToolSceneModelObject</c> is a managed scene object native pushes its state, materials and pose to
/// (<see cref="ToolModels"/>). Lighting objects: a native tool's lights, envmaps, light probe volumes and skies are managed
/// scene objects made from a plain description (<see cref="Light"/>, <see cref="EnvMap"/>, <see cref="LightProbeVolume"/>,
/// <see cref="Sky"/>; <see cref="ToolLighting"/>). Worlds: a native tool's world is a managed <see cref="SceneWorld"/> it
/// keeps by handle (<see cref="CreateWorld"/>), and its frame's end is one call (<see cref="EndFrame"/>).
/// </summary>
internal static unsafe class ToolSceneHost
{
	/// <summary><c>IToolSceneHost</c>, as native lays it out.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Table
	{
		public const int CurrentVersion = 6;

		public int Version;
		public int Padding;

		/// <summary>World (managed handle), overlay, its geometry and text pulls. Returns the overlay's handle, 0 for no world.</summary>
		public delegate* unmanaged< int, IntPtr, IntPtr, IntPtr, int > AddOverlay;

		/// <summary>An overlay's handle.</summary>
		public delegate* unmanaged< int, void > RemoveOverlay;

		/// <summary>World (managed handle) and a mesh object's state. Returns its handle, 0 for no world.</summary>
		public delegate* unmanaged< int, MeshObjectState*, int > CreateMeshObject;

		/// <summary>A mesh object's handle and its state now.</summary>
		public delegate* unmanaged< int, MeshObjectState*, void > SetMeshObjectState;

		/// <summary>A mesh object's handle and what it draws (<see cref="Mesh"/>), or null for nothing.</summary>
		public delegate* unmanaged< int, Mesh*, void > SetMesh;

		/// <summary>A mesh object's handle.</summary>
		public delegate* unmanaged< int, void > DeleteMeshObject;

		/// <summary>World (managed handle), model (a new <c>HModelStrong</c>, ours), animated, state. Returns its handle, 0 for none.</summary>
		public delegate* unmanaged< int, IntPtr, int, ModelState*, int > CreateModel;

		/// <summary>A model object's handle and its state now.</summary>
		public delegate* unmanaged< int, ModelState*, void > SetModelState;

		/// <summary>Handle, the whole object's override, a count and that many overrides by material index (each null or ours).</summary>
		public delegate* unmanaged< int, IntPtr, int, IntPtr*, void > SetModelMaterials;

		/// <summary>Handle, a count and that many object-space bones (<c>CTransform</c>, <see cref="Bone"/>).</summary>
		public delegate* unmanaged< int, int, Bone*, void > SetModelBones;

		/// <summary>Handle, a count and that many flex controller weights.</summary>
		public delegate* unmanaged< int, int, float*, void > SetModelFlex;

		/// <summary>Handle, a count and that many extra vertex streams (<see cref="VertexStream"/>).</summary>
		public delegate* unmanaged< int, int, VertexStream*, void > SetModelVertexStreams;

		/// <summary>A model object's handle.</summary>
		public delegate* unmanaged< int, void > DeleteModel;

		/// <summary>World (managed handle) and a light's description. Returns its handle, 0 for none.</summary>
		public delegate* unmanaged< int, Light*, int > CreateLight;

		/// <summary>A light's handle and its description now.</summary>
		public delegate* unmanaged< int, Light*, void > SetLight;

		/// <summary>World (managed handle) and an envmap's description. Returns its handle, 0 for none.</summary>
		public delegate* unmanaged< int, EnvMap*, int > CreateEnvMap;

		/// <summary>World (managed handle) and a light probe volume's description. Returns its handle, 0 for none.</summary>
		public delegate* unmanaged< int, LightProbeVolume*, int > CreateLightProbeVolume;

		/// <summary>World (managed handle) and a sky's description (its material ours). Returns its handle, 0 for none.</summary>
		public delegate* unmanaged< int, Sky*, int > CreateSky;

		/// <summary>A sky's handle and its description now (its material ours).</summary>
		public delegate* unmanaged< int, Sky*, void > SetSky;

		/// <summary>A light's, envmap's, light probe volume's or sky's handle.</summary>
		public delegate* unmanaged< int, void > DeleteLighting;

		/// <summary>A debug name (UTF-8). Returns the new world's handle, never 0.</summary>
		public delegate* unmanaged< IntPtr, int > CreateWorld;

		/// <summary>A world's handle (<see cref="CreateWorld"/>'s).</summary>
		public delegate* unmanaged< int, void > DestroyWorld;

		/// <summary>The end of a tool frame.</summary>
		public delegate* unmanaged< void > EndFrame;
	}

	/// <summary>
	/// <c>ToolSceneLight_t</c>: a native tool light's description, field for field <see cref="SceneLight.LightDescription"/>,
	/// and whether it's on; valid during the call.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Light
	{
		public SceneLight.LightDescription Description;
		public int RenderingEnabled;
	}

	/// <summary><c>ToolSceneEnvMap_t</c>: a native tool envmap, valid during the call.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct EnvMap
	{
		public Matrix3x4 Transform;
		public Vector3 BoxProjectMins;
		public Vector3 BoxProjectMaxs;
		public Vector3 Color;
		public float Feathering;
		public int ProjectionMode;
		public int RenderPriority;
		public int InfiniteBounds;
		public int RenderingEnabled;

		/// <summary>Its cube's resource name (UTF-8), or null for a black cube.</summary>
		public IntPtr Texture;
	}

	/// <summary><c>ToolSceneLightProbeVolume_t</c>: a native tool light probe volume, valid during the call.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct LightProbeVolume
	{
		public Matrix3x4 Transform;
		public Vector3 BoxMins;
		public Vector3 BoxMaxs;
		public int Handshake;
		public int RenderPriority;
		public int RenderingEnabled;
		public int LightGroupCount;

		/// <summary>Its light groups' string tokens.</summary>
		public uint* LightGroups;

		/// <summary>Its textures' resource names (UTF-8), each null for black.</summary>
		public IntPtr Texture, IndicesTexture, ScalarsTexture;

		/// <summary>Whether it shows Hammer's selection checkerboard in these two RGBA8 colours.</summary>
		public int SelectionTexture;
		public uint SelectionChecker;
		public uint SelectionBoard;
		public int Padding;
	}

	/// <summary><c>ToolSceneSky_t</c>: a native tool sky, valid during the call.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Sky
	{
		public Matrix3x4 Transform;
		public Vector3 Tint;
		public int FogType;
		public float FogMinStart, FogMinEnd, FogMaxStart, FogMaxEnd;
		public int RenderingEnabled;
		public int Padding;

		/// <summary>A new <c>HMaterialStrongCopyable</c>, ours to take, or null for none.</summary>
		public IntPtr Material;
	}

	/// <summary><c>ToolSceneMeshObjectState_t</c>: a native mesh object's state, valid during the call.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct MeshObjectState
	{
		/// <summary>Its <c>matrix3x4_t</c>, row by row.</summary>
		public Matrix3x4 Transform;

		/// <summary>Its flags, without native's internal ones.</summary>
		public ulong Flags;

		/// <summary>Linear colour and alpha.</summary>
		public Vector4 Tint;

		/// <summary>World-space bounds.</summary>
		public Vector3 BoundsMin, BoundsMax;
		public uint LayerMatchId;
		public int RenderingEnabled;
	}

	/// <summary><c>ToolSceneModelState_t</c>: a native model object's state, valid during the call.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct ModelState
	{
		/// <summary>Its <c>matrix3x4_t</c>, row by row.</summary>
		public Matrix3x4 Transform;
		public ulong Flags;
		public ulong MeshGroupMask;

		/// <summary>Linear colour and alpha.</summary>
		public Vector4 Tint;
		public Vector3 LightingOrigin;
		public int HasLightingOrigin;
		public uint LayerMatchId;
		public int Lod;
		public int RenderingEnabled;
		public int Batchable;

		/// <summary>The material group's name (UTF-8), or null.</summary>
		public IntPtr MaterialGroup;
	}

	/// <summary><c>CTransform</c>: position and uniform scale, then rotation.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Bone
	{
		public Vector3 Position;
		public float Scale;
		public Rotation Rotation;

		public readonly Transform ToTransform() => new( Position, Rotation, Scale );
	}

	/// <summary><c>ToolSceneVertexStream_t</c>: an extra vertex stream of a draw, valid during the call.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct VertexStream
	{
		public int Mesh;
		public int DrawCall;

		/// <summary>Its name's string token.</summary>
		public uint Name;
		public int PrimitiveFlags;
		public int VertexSize;
		public int VertexCount;
		public IntPtr Vertices;
	}

	/// <summary>
	/// <c>ToolSceneMesh_t</c>: a native mesh object's CPU data, valid during the call. Field offsets are into each vertex,
	/// -1 for a field it doesn't have.
	/// </summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct Mesh
	{
		public IntPtr Vertices;
		public IntPtr Indices;
		public int VertexCount;
		public int VertexSize;
		public int IndexCount;
		public int IndexSize;
		public int VertsPerPrimitive;
		public int Position;
		public int Normal;
		public int Tangent;
		public int TangentSize;
		public int TexCoord;
		public int TexCoordSize;
		public int Color;

		/// <summary>A new <c>HMaterialStrongCopyable</c>, which is ours to take (<see cref="Material.FromNative"/>).</summary>
		public IntPtr Material;

		/// <summary>The object's own <c>CRenderAttributes</c>, alive as long as it is.</summary>
		public IntPtr Attributes;
	}

	static Table* table;

	/// <summary>
	/// Held through every call native makes: Hammer updates its renderables on worker threads (<c>ParallelProcess</c>), and
	/// the managed objects they make and change aren't safe to make or change at once.
	/// </summary>
	internal static readonly object Gate = new();

	/// <summary>Mesh hand-overs so far: all, those with nothing to draw, and those for a handle that isn't a mesh object (checks).</summary>
	internal static int MeshCalls, MeshesCleared, MeshesMissed;

	/// <summary>The overlays native has added, by world.</summary>
	internal static OverlayRegistry Overlays { get; } = new();

	/// <summary>
	/// The table (<c>GetToolSceneHost</c>): made the first time native asks, and kept for the process, as native modules keep
	/// its address.
	/// </summary>
	internal static Table* Get()
	{
		// Native modules may first ask from worker threads, and tests from several at once
		lock ( Gate )
		{
			return table is null ? Make() : table;
		}
	}

	static Table* Make()
	{
		var made = (Table*)NativeMemory.AllocZeroed( (nuint)sizeof( Table ) );
		made->Version = Table.CurrentVersion;
		made->AddOverlay = &AddOverlay;
		made->RemoveOverlay = &RemoveOverlay;
		made->CreateMeshObject = &CreateMeshObject;
		made->SetMeshObjectState = &SetMeshObjectState;
		made->SetMesh = &SetMesh;
		made->DeleteMeshObject = &DeleteMeshObject;
		made->CreateModel = &CreateModel;
		made->SetModelState = &SetModelState;
		made->SetModelMaterials = &SetModelMaterials;
		made->SetModelBones = &SetModelBones;
		made->SetModelFlex = &SetModelFlex;
		made->SetModelVertexStreams = &SetModelVertexStreams;
		made->DeleteModel = &DeleteModel;
		made->CreateLight = &CreateLight;
		made->SetLight = &SetLight;
		made->CreateEnvMap = &CreateEnvMap;
		made->CreateLightProbeVolume = &CreateLightProbeVolume;
		made->CreateSky = &CreateSky;
		made->SetSky = &SetSky;
		made->DeleteLighting = &DeleteLighting;
		made->CreateWorld = &CreateWorld;
		made->DestroyWorld = &DestroyWorld;
		made->EndFrame = &EndFrame;
		table = made;
		return table;
	}

	[UnmanagedCallersOnly]
	static int AddOverlay( int world, IntPtr overlay, IntPtr geometry, IntPtr text )
	{
		try
		{
			lock ( Gate )
			{
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null ) return 0;

				return Overlays.Add( sceneWorld, overlay, geometry, text );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene overlay: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static int CreateMeshObject( int world, MeshObjectState* state )
	{
		try
		{
			lock ( Gate )
			{
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null || state is null ) return 0;

				return ToolMeshes.Create( sceneWorld, *state );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene mesh object: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static void SetMeshObjectState( int handle, MeshObjectState* state )
	{
		try
		{
			lock ( Gate )
			{
				if ( state is not null ) ToolMeshes.SetState( handle, *state );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene mesh object: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void SetMesh( int handle, Mesh* mesh )
	{
		try
		{
			lock ( Gate )
			{
				// Take the material whatever happens: native made a strong handle for us
				var material = mesh is null || mesh->Material == IntPtr.Zero ? null : Material.FromNative( mesh->Material );
				TrackMaterial( material );
				MeshCalls++;
				if ( mesh is null ) MeshesCleared++;
				if ( !ToolMeshes.Set( handle, mesh is null ? null : ToolMeshes.Read( mesh, material ) ) ) MeshesMissed++;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene mesh: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void DeleteMeshObject( int handle )
	{
		try
		{
			lock ( Gate )
			{
				ToolMeshes.Delete( handle );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene mesh object: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static int CreateModel( int world, IntPtr model, int animated, ModelState* state )
	{
		try
		{
			lock ( Gate )
			{
				// Take the model whatever happens: native made a strong handle for us
				var taken = model == IntPtr.Zero ? null : Model.FromNative( model );
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null || taken is null || state is null ) return 0;

				return ToolModels.Create( sceneWorld, taken, animated != 0, *state );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static void SetModelState( int handle, ModelState* state )
	{
		try
		{
			lock ( Gate )
			{
				if ( state is not null ) ToolModels.SetState( handle, *state );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void SetModelMaterials( int handle, IntPtr whole, int count, IntPtr* overrides )
	{
		try
		{
			lock ( Gate )
			{
				// Take every material native made a strong handle for, whatever happens
				var wholeMaterial = whole == IntPtr.Zero ? null : Material.FromNative( whole );
				TrackMaterial( wholeMaterial );
				var byIndex = new Material[Math.Max( count, 0 )];
				for ( int i = 0; i < byIndex.Length; i++ )
				{
					byIndex[i] = overrides[i] == IntPtr.Zero ? null : Material.FromNative( overrides[i] );
					TrackMaterial( byIndex[i] );
				}

				ToolModels.SetMaterials( handle, wholeMaterial, byIndex );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void SetModelBones( int handle, int count, Bone* bones )
	{
		try
		{
			lock ( Gate )
			{
				if ( count <= 0 || bones is null ) return;

				var local = new Transform[count];
				for ( int i = 0; i < count; i++ ) local[i] = bones[i].ToTransform();
				ToolModels.SetBones( handle, local );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void SetModelFlex( int handle, int count, float* weights )
	{
		try
		{
			lock ( Gate )
			{
				if ( count > 0 && weights is not null ) ToolModels.SetFlex( handle, new ReadOnlySpan<float>( weights, count ) );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void SetModelVertexStreams( int handle, int count, VertexStream* streams )
	{
		try
		{
			lock ( Gate )
			{
				var copied = new ToolModels.VertexStream[streams is null ? 0 : Math.Max( count, 0 )];
				for ( int i = 0; i < copied.Length; i++ )
				{
					ref readonly var stream = ref streams[i];
					var bytes = stream.Vertices == IntPtr.Zero || stream.VertexSize <= 0 || stream.VertexCount <= 0
						? Array.Empty<byte>()
						: new ReadOnlySpan<byte>( (void*)stream.Vertices, stream.VertexSize * stream.VertexCount ).ToArray();
					copied[i] = new ToolModels.VertexStream( stream.Mesh, stream.DrawCall, stream.Name, stream.PrimitiveFlags, stream.VertexSize, bytes );
				}

				ToolModels.SetVertexStreams( handle, copied );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void DeleteModel( int handle )
	{
		try
		{
			lock ( Gate )
			{
				ToolModels.Delete( handle );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene model: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static int CreateLight( int world, Light* light )
	{
		try
		{
			lock ( Gate )
			{
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null || light is null ) return 0;

				return ToolLighting.CreateLight( sceneWorld, *light );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene light: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static void SetLight( int handle, Light* light )
	{
		try
		{
			lock ( Gate )
			{
				if ( light is not null ) ToolLighting.SetLight( handle, *light );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene light: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static int CreateEnvMap( int world, EnvMap* envMap )
	{
		try
		{
			lock ( Gate )
			{
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null || envMap is null ) return 0;

				return ToolLighting.CreateEnvMap( sceneWorld, *envMap, Utf8( envMap->Texture ) );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene envmap: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static int CreateLightProbeVolume( int world, LightProbeVolume* volume )
	{
		try
		{
			lock ( Gate )
			{
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null || volume is null ) return 0;

				var groups = volume->LightGroups is null || volume->LightGroupCount <= 0 ? [] : new ReadOnlySpan<uint>( volume->LightGroups, volume->LightGroupCount ).ToArray();
				var textures = (Utf8( volume->Texture ), Utf8( volume->IndicesTexture ), Utf8( volume->ScalarsTexture ));
				return ToolLighting.CreateLightProbeVolume( sceneWorld, *volume, textures, groups );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene light probe volume: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static int CreateSky( int world, Sky* sky )
	{
		try
		{
			lock ( Gate )
			{
				// Take the material whatever happens: native made a strong handle for us
				var material = sky is null || sky->Material == IntPtr.Zero ? null : Material.FromNative( sky->Material );
				TrackMaterial( material );
				var sceneWorld = Sandbox.HandleIndex.Get<SceneWorld>( world );
				if ( sceneWorld is null || sky is null ) return 0;

				return ToolLighting.CreateSky( sceneWorld, *sky, material );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene sky: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static void SetSky( int handle, Sky* sky )
	{
		try
		{
			lock ( Gate )
			{
				var material = sky is null || sky->Material == IntPtr.Zero ? null : Material.FromNative( sky->Material );
				TrackMaterial( material );
				if ( sky is not null ) ToolLighting.SetSky( handle, *sky, material );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene sky: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void DeleteLighting( int handle )
	{
		try
		{
			lock ( Gate )
			{
				ToolLighting.Delete( handle );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene lighting: {e.Message}" );
		}
	}

	// The file materials native tools gave their objects (meshes', models', skies'), weakly: native's tools change their
	// values in place (the material editor's edits), which the device's copies follow (FollowMaterials)
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Material, object> trackedMaterials = new();
	static readonly List<WeakReference<Material>> followedMaterials = new();
	static readonly Material[] following = new Material[MaterialsFollowedPerFrame];
	static int nextFollowed;
	static ulong followedFrame;

	/// <summary>How many of them follow native each frame: a preview's every frame, a map's in turn.</summary>
	const int MaterialsFollowedPerFrame = 8;

	static void TrackMaterial( Material material )
	{
		if ( material is null || string.IsNullOrEmpty( material.FilePath ) ) return;
		lock ( followedMaterials )
		{
			if ( trackedMaterials.TryGetValue( material, out _ ) ) return;
			trackedMaterials.Add( material, null );
			followedMaterials.Add( new WeakReference<Material>( material ) );
		}
	}

	/// <summary>
	/// Once a frame, as a view draws: the device's copies of the materials native tools draw take the values their tools
	/// set on them in place (<see cref="Material.FollowNativeValues"/>), a few each frame. Main thread.
	/// </summary>
	internal static void FollowMaterials()
	{
		if ( followedFrame == Sandbox.Application.FrameCount || Material.FollowNativeValues is not { } follow ) return;
		followedFrame = Sandbox.Application.FrameCount;

		var count = 0;
		lock ( followedMaterials )
		{
			for ( int i = Math.Min( MaterialsFollowedPerFrame, followedMaterials.Count ); i > 0 && followedMaterials.Count > 0; i-- )
			{
				if ( nextFollowed >= followedMaterials.Count ) nextFollowed = 0;
				if ( followedMaterials[nextFollowed].TryGetTarget( out var material ) && material.IsValid )
				{
					following[count++] = material;
					nextFollowed++;
				}
				else followedMaterials.RemoveAt( nextFollowed );
			}
		}

		for ( int i = 0; i < count; i++ )
		{
			follow( following[i] );
			following[i] = null;
		}
	}

	static string Utf8( IntPtr text ) => text == IntPtr.Zero ? null : Marshal.PtrToStringUTF8( text );

	/// <summary>The worlds native tools made (<see cref="CreateWorld"/>), by handle.</summary>
	static readonly Dictionary<int, SceneWorld> worlds = new();

	/// <summary>How many worlds native tools keep now.</summary>
	internal static int WorldCount
	{
		get
		{
			lock ( worlds ) return worlds.Count;
		}
	}

	[UnmanagedCallersOnly]
	static int CreateWorld( IntPtr debugName )
	{
		try
		{
			lock ( Gate )
			{
				var world = SceneWorld.ForTool();
				lock ( worlds ) worlds[world.ToolHandle] = world;
				return world.ToolHandle;
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene world: {e.Message}" );
			return 0;
		}
	}

	[UnmanagedCallersOnly]
	static void DestroyWorld( int handle )
	{
		try
		{
			lock ( Gate )
			{
				SceneWorld world;
				lock ( worlds )
				{
					if ( !worlds.Remove( handle, out world ) ) return;
				}

				// Overlays native left in it go with it
				Overlays.Forget( world );
				world.Destroy();
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene world: {e.Message}" );
		}
	}

	[UnmanagedCallersOnly]
	static void EndFrame()
	{
		try
		{
			lock ( Gate )
			{
				EndToolFrame();
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene frame: {e.Message}" );
		}
	}

	/// <summary>The end of a tool frame: the objects deleted in native tools' worlds since the last leave them.</summary>
	internal static void EndToolFrame()
	{
		SceneWorld[] made;
		lock ( worlds ) made = worlds.Values.ToArray();
		foreach ( var world in made ) world.DeletePendingObjects();
	}

	[UnmanagedCallersOnly]
	static void RemoveOverlay( int handle )
	{
		try
		{
			lock ( Gate )
			{
				Overlays.Remove( handle );
			}
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Tool scene overlay: {e.Message}" );
		}
	}
}

/// <summary>
/// Native tool overlays by world, in the order they were added. Removing one leaves a gap that the world's next look-up
/// closes, so a tool tearing down thousands of vertex lists at once doesn't shift its list each time.
/// </summary>
internal sealed unsafe class OverlayRegistry
{
	/// <summary>A native overlay and its pulls.</summary>
	internal sealed class Overlay
	{
		public int Handle;
		public IntPtr Native;
		public delegate* unmanaged< IntPtr, int, ToolSceneViews.Geometry*, ToolSceneViews.ToolVertex*, int, int > Geometry;
		public delegate* unmanaged< IntPtr, ToolSceneViews.Text*, int > Text;
		public bool Removed;
	}

	sealed class WorldOverlays
	{
		public readonly List<Overlay> Items = new();
		public int Removed;
	}

	readonly Dictionary<int, (object World, Overlay Overlay)> handles = new();
	readonly Dictionary<object, WorldOverlays> worlds = new();
	int lastHandle;

	/// <summary>Held while adding, removing or walking a world's overlays.</summary>
	public object Lock { get; } = new();

	/// <summary>How many overlays there are in all worlds.</summary>
	public int Count
	{
		get
		{
			lock ( Lock ) return handles.Count;
		}
	}

	/// <summary>Keep <paramref name="native"/> in <paramref name="world"/>; its handle, never 0.</summary>
	public int Add( object world, IntPtr native, IntPtr geometry, IntPtr text )
	{
		ArgumentNullException.ThrowIfNull( world );

		lock ( Lock )
		{
			if ( ++lastHandle <= 0 ) lastHandle = 1;
			var overlay = new Overlay
			{
				Handle = lastHandle,
				Native = native,
				Geometry = (delegate* unmanaged< IntPtr, int, ToolSceneViews.Geometry*, ToolSceneViews.ToolVertex*, int, int >)geometry,
				Text = (delegate* unmanaged< IntPtr, ToolSceneViews.Text*, int >)text,
			};

			worlds.GetOrCreate( world ).Items.Add( overlay );
			handles[overlay.Handle] = (world, overlay);
			return overlay.Handle;
		}
	}

	/// <summary>Forget an overlay. False for a handle that isn't one (0, or removed already).</summary>
	public bool Remove( int handle )
	{
		lock ( Lock )
		{
			if ( !handles.Remove( handle, out var entry ) ) return false;

			entry.Overlay.Removed = true;
			var list = worlds[entry.World];
			list.Removed++;
			if ( list.Removed == list.Items.Count ) worlds.Remove( entry.World );
			return true;
		}
	}

	/// <summary>Forget every overlay in <paramref name="world"/> (it's gone).</summary>
	public void Forget( object world )
	{
		lock ( Lock )
		{
			if ( world is null || !worlds.Remove( world, out var list ) ) return;

			foreach ( var overlay in list.Items )
			{
				overlay.Removed = true;
				handles.Remove( overlay.Handle );
			}
		}
	}

	/// <summary>
	/// <paramref name="world"/>'s overlays in the order they were added; empty for none. Walk it holding <see cref="Lock"/>.
	/// </summary>
	public IReadOnlyList<Overlay> In( object world )
	{
		lock ( Lock )
		{
			if ( world is null || !worlds.TryGetValue( world, out var list ) ) return Array.Empty<Overlay>();

			if ( list.Removed > 0 )
			{
				list.Items.RemoveAll( x => x.Removed );
				list.Removed = 0;
			}

			return list.Items;
		}
	}
}
