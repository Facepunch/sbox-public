using System;

namespace Editor;

/// <summary>
/// The lighting objects native tools keep (<c>CToolSceneLightObject</c>, <c>CToolSceneSkyObject</c> and the envmaps and
/// light probe volumes of <c>CToolSceneLightingObject</c>; <c>IToolSceneHost::CreateLight</c> and its family): managed
/// scene objects in the tool's world, made from a plain description. A light is a <see cref="SceneLight"/> the tool views
/// light with through stand-ins (<see cref="ToolSceneViews.ToolLights"/>), taking its whole description again when native
/// changes it; an envmap is a <see cref="SceneCubemap"/>, a probe volume a <see cref="SceneLightProbe"/> (both made anew
/// when native's change), a sky a <see cref="SceneSkyBox"/>. The black cube and volume native's scene system lent textures
/// that hadn't been baked are made here (<see cref="BlackCube"/>, <see cref="BlackVolume"/>), as is Hammer's selection
/// checkerboard for a probe volume (<see cref="SelectionTexture"/>).
/// </summary>
internal static class ToolLighting
{
	sealed class Entry
	{
		public SceneObject Object;

		// A sky's last state, its material apart (a sky made without one has no object until it gets one)
		public ToolSceneHost.Sky Sky;
		public Material SkyMaterial;
		public SceneWorld World;
	}

	static readonly Dictionary<int, Entry> entries = new();
	static readonly object gate = new();
	static int lastHandle;

	/// <summary>How many lighting objects native tools keep now.</summary>
	internal static int Count
	{
		get
		{
			lock ( gate ) return entries.Count;
		}
	}

	/// <summary>Lights, envmaps, probe volumes and skies made so far, and changes pushed to lights and skies (checks).</summary>
	internal static int Lights, EnvMaps, ProbeVolumes, Skies, Pushes;

	/// <summary>The scene object behind a handle, or null (a sky with no material has none).</summary>
	internal static SceneObject Get( int handle )
	{
		lock ( gate ) return entries.TryGetValue( handle, out var entry ) ? entry.Object : null;
	}

	/// <summary>A light in <paramref name="world"/> as native describes it; its handle, 0 for a light of no type.</summary>
	internal static int CreateLight( SceneWorld world, in ToolSceneHost.Light light )
	{
		ArgumentNullException.ThrowIfNull( world );
		if ( light.Description.Type == 0 ) return 0; // MATERIAL_LIGHT_DISABLE: CreateLight made none

		var made = SceneLight.ForTool( world, light.Description );
		if ( light.RenderingEnabled == 0 ) made.RenderingEnabled = false;
		Lights++;
		return Add( new Entry { Object = made } );
	}

	/// <summary>A light's description now.</summary>
	internal static void SetLight( int handle, in ToolSceneHost.Light light )
	{
		if ( Find( handle )?.Object is not SceneLight made ) return;

		made.SetToolDescription( light.Description );
		var enabled = light.RenderingEnabled != 0;
		if ( made.RenderingEnabled != enabled ) made.RenderingEnabled = enabled;
		Pushes++;
	}

	/// <summary>An envmap in <paramref name="world"/>, its cube loaded by <paramref name="texture"/> (black for none).</summary>
	internal static int CreateEnvMap( SceneWorld world, in ToolSceneHost.EnvMap envMap, string texture )
	{
		ArgumentNullException.ThrowIfNull( world );

		var cube = LoadTexture( texture ) ?? BlackCube;
		var color = new Color( envMap.Color.x, envMap.Color.y, envMap.Color.z );
		var made = new SceneCubemap( world, cube, new BBox( envMap.BoxProjectMins, envMap.BoxProjectMaxs ), ToolModels.ToTransform( envMap.Transform ),
			color, envMap.Feathering, (int)SceneCubemap.ProjectionMode.Box ); // as native drew every map probe, whatever its mode
		if ( envMap.RenderPriority != 0 ) made.Priority = envMap.RenderPriority;
		if ( envMap.InfiniteBounds != 0 ) made.KeepInfiniteBounds();
		if ( envMap.RenderingEnabled == 0 ) made.RenderingEnabled = false;
		EnvMaps++;
		return Add( new Entry { Object = made } );
	}

	/// <summary>A light probe volume in <paramref name="world"/>, its textures loaded by name (black for none).</summary>
	internal static int CreateLightProbeVolume( SceneWorld world, in ToolSceneHost.LightProbeVolume volume, (string Probe, string Indices, string Scalars) textures, uint[] lightGroups )
	{
		ArgumentNullException.ThrowIfNull( world );

		var probe = volume.SelectionTexture != 0 ? SelectionTexture( volume.SelectionChecker, volume.SelectionBoard ) : LoadTexture( textures.Probe ) ?? BlackVolume;
		var indices = LoadTexture( textures.Indices ) ?? BlackVolume;
		var scalars = LoadTexture( textures.Scalars ) ?? BlackVolume;
		var made = new SceneLightProbe( world, probe, indices, scalars, new BBox( volume.BoxMins, volume.BoxMaxs ), ToolModels.ToTransform( volume.Transform ),
			volume.Handshake, volume.RenderPriority, lightGroups: lightGroups.Length > 0 ? lightGroups : null );
		if ( volume.RenderingEnabled == 0 ) made.RenderingEnabled = false;
		ProbeVolumes++;
		return Add( new Entry { Object = made } );
	}

	/// <summary>A sky in <paramref name="world"/>; with no material it draws nothing until it gets one.</summary>
	internal static int CreateSky( SceneWorld world, in ToolSceneHost.Sky sky, Material material )
	{
		ArgumentNullException.ThrowIfNull( world );

		var entry = new Entry { World = world };
		ApplySky( entry, sky, material );
		Skies++;
		return Add( entry );
	}

	/// <summary>A sky's description now.</summary>
	internal static void SetSky( int handle, in ToolSceneHost.Sky sky, Material material )
	{
		if ( Find( handle ) is not { World: not null } entry ) return;

		ApplySky( entry, sky, material );
		Pushes++;
	}

	static void ApplySky( Entry entry, in ToolSceneHost.Sky sky, Material material )
	{
		if ( material is not null && material.IsError ) material = null;

		if ( material != entry.SkyMaterial )
		{
			entry.SkyMaterial = material;
			if ( material is null )
			{
				entry.Object?.Delete();
				entry.Object = null;
			}
			else if ( entry.Object is SceneSkyBox made && made.IsValid() )
			{
				made.SkyMaterial = material;
			}
			else
			{
				entry.Object = new SceneSkyBox( entry.World, material );
				entry.Sky = default; // everything below applies to the new sky
				entry.Sky.Tint = Vector3.One;
				entry.Sky.FogType = (int)SceneSkyBox.FogType.Distance;
				entry.Sky.FogMinStart = -25;
				entry.Sky.FogMinEnd = -35;
				entry.Sky.FogMaxStart = 25;
				entry.Sky.FogMaxEnd = 35;
				entry.Sky.RenderingEnabled = 1; // its transform (zeroed) is placed below whatever native's is
			}
		}

		if ( entry.Object is SceneSkyBox skyBox )
		{
			ref var last = ref entry.Sky;
			if ( !sky.Transform.Equals( last.Transform ) ) skyBox.Transform = ToolModels.ToTransform( sky.Transform );
			if ( sky.Tint != last.Tint ) skyBox.SkyTint = new Color( sky.Tint.x, sky.Tint.y, sky.Tint.z );
			if ( sky.FogType != last.FogType || sky.FogMinStart != last.FogMinStart || sky.FogMinEnd != last.FogMinEnd || sky.FogMaxStart != last.FogMaxStart || sky.FogMaxEnd != last.FogMaxEnd )
			{
				skyBox.FogParams = new SceneSkyBox.FogParamInfo
				{
					FogType = (SceneSkyBox.FogType)sky.FogType,
					FogMinStart = sky.FogMinStart,
					FogMinEnd = sky.FogMinEnd,
					FogMaxStart = sky.FogMaxStart,
					FogMaxEnd = sky.FogMaxEnd,
				};
			}
			if ( sky.RenderingEnabled != last.RenderingEnabled ) skyBox.RenderingEnabled = sky.RenderingEnabled != 0;
		}

		entry.Sky = sky;
		entry.Sky.Material = IntPtr.Zero; // ours already
	}

	/// <summary>Delete it.</summary>
	internal static void Delete( int handle )
	{
		Entry entry;
		lock ( gate )
		{
			if ( !entries.Remove( handle, out entry ) ) return;
		}

		entry.Object?.Delete();
	}

	static int Add( Entry entry )
	{
		lock ( gate )
		{
			if ( ++lastHandle <= 0 ) lastHandle = 1;
			entries[lastHandle] = entry;
			return lastHandle;
		}
	}

	static Entry Find( int handle )
	{
		lock ( gate ) return entries.TryGetValue( handle, out var entry ) ? entry : null;
	}

	static Texture LoadTexture( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return null;

		var texture = Texture.Load( name, false );
		return texture is null || texture.IsError ? null : texture;
	}

	/// <summary>A black cube (transparent black, 1 pixel a face): what an envmap with no baked cube reflects.</summary>
	internal static Texture BlackCube => blackCube ??= Texture.CreateCube( 1, 1 ).WithName( "toolscene_black_cube" ).WithData( new byte[4 * 6] ).Finish();
	static Texture blackCube;

	/// <summary>A black volume (transparent black, 2x2x2): what a probe volume's textures are when not baked.</summary>
	internal static Texture BlackVolume => blackVolume ??= Texture.CreateVolume( 2, 2, 2 ).WithName( "toolscene_black_volume" ).WithData( new byte[4 * 8] ).Finish();
	static Texture blackVolume;

	/// <summary>The size of a side of Hammer's selection checkerboard, in cells.</summary>
	internal const int SelectionCells = 128;

	static (uint Checker, uint Board, Texture Texture) selection;

	/// <summary>
	/// Hammer's selection checkerboard for a probe volume: <see cref="SelectionCells"/> cells a side, each of its six
	/// ambient cube layers stacked in depth, alternating <paramref name="checker"/> and <paramref name="board"/> (RGBA8,
	/// RGBM encoded by native). Made once for the editor's life (native kept its own while any volume existed).
	/// </summary>
	internal static Texture SelectionTexture( uint checker, uint board )
	{
		if ( selection.Texture is not null && selection.Checker == checker && selection.Board == board ) return selection.Texture;

		var texture = Texture.CreateVolume( SelectionCells, SelectionCells, SelectionCells * 6 ).WithName( "LightProbeVolumeDebugColors" ).WithData( SelectionPixels( checker, board ) ).Finish();
		selection = (checker, board, texture);
		return texture;
	}

	/// <summary>The checkerboard's RGBA8 pixels: cell (x, y, z) of each layer is <paramref name="checker"/> where x + y + z is even.</summary>
	internal static byte[] SelectionPixels( uint checker, uint board, int cells = SelectionCells )
	{
		var pixels = new byte[cells * cells * cells * 6 * 4];
		var span = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( pixels.AsSpan() );
		var i = 0;
		for ( int layer = 0; layer < 6; layer++ )
			for ( int z = 0; z < cells; z++ )
				for ( int y = 0; y < cells; y++ )
					for ( int x = 0; x < cells; x++ )
						span[i++] = ((x + y + z) & 1) == 0 ? checker : board;
		return pixels;
	}
}
