using Editor;
using NativeEngine;
using Sandbox.Rendering;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

public sealed partial class BakedLightmap : ISceneCompile
{
	// BinnedLight (sbox/classes/binned_light.slangh), as the light binner uploads it
	static int GpuLightSize => System.Runtime.CompilerServices.Unsafe.SizeOf<Borealis.Features.LightBinnerFeature.GpuLight>();

	// How far from a triangle a bilinear tap on it reaches. Charts are padded by more
	const float Reach = 1.42f;

	// Luxel in lightmap_bake_cs.shader
	[StructLayout( LayoutKind.Explicit, Size = 64 )]
	struct Luxel
	{
		[FieldOffset( 0 )] public Vector3 Position;

		// Where it is in the lightmap, x and y 16 bits each, for the live preview
		[FieldOffset( 12 )] public uint Pixel;

		[FieldOffset( 16 )] public Vector3 Normal;

		// A luxel across and down the surface
		[FieldOffset( 32 )] public Vector3 Du;

		// 1 for a chart under a luxel across
		[FieldOffset( 44 )] public float Thin;
		[FieldOffset( 48 )] public Vector3 Dv;
	}

	// Tangent is the material's, with the side its bitangent is on
	readonly record struct BakeVertex( Vector3 Position, Vector3 Normal, Vector4 Tangent, Vector2 Uv );

	// Surface in lightmap_bake_cs.shader
	readonly record struct BakeSurface( Vector4 Albedo, Vector4 Emission );

	// A traced triangle: its surface, and its corners in the lightmap with Uv0.x below 0 if it isn't in it
	readonly record struct BakeTriangle( uint Surface, Vector2 Uv0, Vector2 Uv1, Vector2 Uv2 );

	[StructLayout( LayoutKind.Sequential )]
	struct BakeLight
	{
		public Vector3 ToSun;
		public uint Channel;
		public float SunSize;
		public Vector3 Fog;
		public uint NoShadows;
	}

	// What a bake lights and the textures it lights it from, which it writes into as it traces. A probe volume's are its
	// ambient light, indices and strengths. With no volume they're the fog's: the light each probe scatters
	sealed record Lightmap( LightmapTextures Textures, Light[] Lights, Light[] Extras, (LightProbeVolume Volume, Texture[] Textures)[] Probes );

	// The bake that's running
	CancellationTokenSource running;

	/// <summary>
	/// The current bake stage and fraction of tracing passes completed. Null when the bake is idle.
	/// </summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public (string Stage, float Fraction)? BakeProgress { get; private set; }

	/// <summary>
	/// Cancel the bake that's running, if one is.
	/// </summary>
	public void Stop() => running?.Cancel();

	// What one buffer upload takes, 2GB of luxels, less room for probes. An 8192 lightmap fills half. Upload past 2GB to fill it
	const long MaxLuxels = 30_000_000;

	/// <summary>
	/// Bake every mesh and lightmapped model in the scene into one lightmap, saved beside the scene. Throws if it
	/// can't or it's cancelled.
	/// </summary>
	public Task Bake( CancellationToken ct = default ) => Bake( ct, null );

	Task Bake( CancellationToken ct, IProgressSection progress )
	{
		var folder = Scene.Editor?.GetSceneFolder() ?? throw new InvalidOperationException( "Save the scene before baking lightmaps." );
		return Bake( folder.WriteFile, ct, progress );
	}

	SceneCompileWork ISceneCompile.GetWork() => new( "Lightmap", "Bake lightmap", context => Bake( context.CancellationToken, context.Progress ) )
	{
		Outputs = BakedFiles(),
		Clear = _ => Clear()
	};

	// Lazy, so a finished bake reports the files it just wrote
	IEnumerable<string> BakedFiles()
	{
		Texture[] textures = [Textures?.Indices, Textures?.Strengths, Textures?.Irradiance, Textures?.Direction, Scene.Get<VolumetricFogController>()?.BakedFogTexture,
			.. Scene.GetAll<LightProbeVolume>().SelectMany( x => new[] { x.Texture, x.IndicesTexture, x.ScalarsTexture } )];

		foreach ( var path in textures.Select( x => x?.ResourcePath ).Where( x => x?.Contains( "_scene_data/lightmaps/" ) == true ) )
			yield return $"{path[(path.IndexOf( "_scene_data/" ) + "_scene_data/".Length)..]}_c";
	}

	/// <summary>
	/// Light the scene from a lightmap and index the lights baked into it. Its textures are saved through write, as they
	/// are or block compressed, or kept in memory without it.
	/// </summary>
	async Task Apply( Lightmap lightmap, Func<string, byte[], string> write, CancellationToken ct = default )
	{
		// Left to pick a format, a vtex compresses it, and light indices don't survive that
		// Probe and fog volumes stay uncompressed, a compressed volume streamed the wrong size on load. Compress them once that's fixed
		// Saved one at a time off the main thread, the live textures lighting the scene until all are. Save them at once if the wait matters
		async Task<Texture> Store( Texture texture, string name, ImageFormat? format = null )
		{
			if ( write is null ) return texture;

			var data = await texture.SaveToVtexAsync( format ?? texture.ImageFormat );
			ct.ThrowIfCancellationRequested();

			var path = Resource.FixPath( write( $"/lightmaps/{name}.vtex_c", data ) );
			g_pResourceSystem.ReloadResource( path );

			var saved = Texture.Load( path );
			if ( !saved.IsValid() || saved.IsError )
				throw new InvalidOperationException( $"Could not load the saved lightmap '{path}'." );

			saved.RefreshNativeDescription();
			return saved;
		}

		var live = lightmap.Textures;
		var textures = new LightmapTextures( await Store( live.Indices, "indices" ), await Store( live.Strengths, "strengths", ImageFormat.BC7 ),
			await Store( live.Irradiance, "irradiance", ImageFormat.BC6H ), await Store( live.Direction, "direction", ImageFormat.BC7 ) );

		var probes = new Texture[lightmap.Probes.Length][];
		for ( int i = 0; i < probes.Length; i++ )
		{
			var (volume, made) = lightmap.Probes[i];
			string[] names = volume is null ? ["fog"] : [$"probes{i}", $"probe_indices{i}", $"probe_strengths{i}"];
			probes[i] = new Texture[made.Length];
			for ( int t = 0; t < made.Length; t++ ) probes[i][t] = await Store( made[t], names[t] );
		}

		ct.ThrowIfCancellationRequested();

		foreach ( var light in Scene.GetAll<Light>() )
		{
			light.BakeLightIndex = Array.IndexOf( lightmap.Lights, light );
			light.BakedIntoIrradiance = Array.IndexOf( lightmap.Extras, light ) >= 0;
			if ( light is not DirectionalLight sun ) continue;

			sun.IncludeStaticShadowCasters = RealtimeSunShadows;
			sun.MixedShadows |= RealtimeSunShadows;
		}

		Textures = textures;

		for ( int i = 0; i < probes.Length; i++ )
		{
			var (volume, made) = (lightmap.Probes[i].Volume, probes[i]);

			if ( volume is null ) (Scene.Get<VolumetricFogController>() ?? new GameObject( Scene, true, "Volumetric Fog" ).Components.Create<VolumetricFogController>()).BakedFogTexture = made[0];
			else (volume.Texture, volume.IndicesTexture, volume.ScalarsTexture) = (made[0], made[1], made[2]);
		}
	}

	/// <summary>
	/// Remove the lightmaps and make every light dynamic again.
	/// </summary>
	public void Clear()
	{
		// One its scene left behind, loading another or leaving Lightmap mode, has nothing there to clear
		if ( Scene.Lightmap != this ) return;

		Scene.Editor?.MarkBakeReferencesChanged();

		// Disabled ones too, or they'd come back with their place in a bake that's gone
		foreach ( var light in Scene.Components.GetAll<Light>( FindMode.EverythingInSelfAndDescendants ) )
			(light.BakeLightIndex, light.BakeLightIndexScale, light.BakedIntoIrradiance) = (-1, 1.0f, false);

		(Textures, LuxelSize) = (null, 0);

		foreach ( var mesh in Scene.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ) )
			mesh.LightmapOffset = null;

		foreach ( var model in Scene.Components.GetAll<ModelRenderer>( FindMode.EverythingInSelfAndDescendants ) )
			model.LightmapOffset = null;

		foreach ( var volume in Scene.Components.GetAll<LightProbeVolume>( FindMode.EverythingInSelfAndDescendants ) )
			(volume.Texture, volume.IndicesTexture, volume.ScalarsTexture) = (null, null, null);

		Scene.Get<VolumetricFogController>()?.BakedFogTexture = null;
		PreviewEnabled = true;
	}

	/// <summary>
	/// Place every mesh and lightmapped model in one lightmap and trace it, with static models casting shadows, lighting
	/// the scene from it as it traces. Its textures are saved at the end through write, which takes a file's name and
	/// data and returns its path, or kept in memory without it. Throws as the other Bake does.
	/// </summary>
	internal async Task Bake( Func<string, byte[], string> write, CancellationToken ct = default, IProgressSection progress = null )
	{
		if ( running is not null ) throw new InvalidOperationException( "A lightmap bake is already running." );

		var timer = System.Diagnostics.Stopwatch.StartNew();

		using var cancel = running = CancellationTokenSource.CreateLinkedTokenSource( ct, progress?.GetCancel() ?? default );
		using var done = new Utility.DisposeAction( () =>
		{
			BakeProgress = null;
			running = null;
		} );

		progress?.Title = "Baking Lightmap";
		progress?.TotalCount = (int)Quality;
		Report( "Unwrapping", 0 );

		void Report( string stage, int completed )
		{
			BakeProgress = (stage, completed / (float)Quality);
			progress?.Subtitle = stage;
			progress?.Current = completed;
		}

		var meshes = Scene.GetAll<MeshComponent>().Where( x => x.Mesh is not null && !x.HideInGame ).ToArray();
		var models = Scene.GetAll<ModelRenderer>().Where( x => x.IsBaked ).ToArray();
		var lit = models.Where( x => x.CanLightmap ).ToArray();
		if ( meshes.Length + lit.Length == 0 ) return;

		// Read on the main thread, so unwrapping needs nothing native or that an edit changes, and the editor keeps drawing through it
		var meshCorners = meshes.Select( x => x.Mesh.LightmapCorners( x.WorldScale ) ).ToArray();
		var litInfo = lit.Select( x => (x.Model, x.BodyGroups, x.LightmapLod, x.WorldScale) ).ToArray();
		foreach ( var model in litInfo )
			LightmapGeometry.Read( model.Model, model.BodyGroups, model.LightmapLod );

		// Search for the smallest luxels that still fit: jump to where the charts' area fills it, then bisect
		var maxSize = (int)Size;
		var luxelSize = float.MaxValue;
		var tooSmall = 0f;
		LightmapGeometry.Draw[][] geometry = null;
		Vector2Int[] corners = null;
		Vector2Int size = default;

		await System.Threading.Tasks.Task.Run( () =>
		{
			// A mesh's charts are the same whatever size a luxel is
			var meshCharts = new LightmapUnwrap.Charts[meshCorners.Length];
			Parallel.For( 0, meshCharts.Length, i => meshCharts[i] = LightmapUnwrap.Split( meshCorners[i].Corners, meshCorners[i].Faces ) );
			var room = Math.Min( (double)maxSize * maxSize, MaxLuxels );
			var luxel = 8f;
			for ( int attempt = 0; attempt < 16 && luxelSize > MathF.Max( 0.25f, tooSmall * 1.02f ); attempt++ )
			{
				cancel.Token.ThrowIfCancellationRequested();

				var sizes = new Vector2Int[meshCharts.Length + litInfo.Length];

				Parallel.For( 0, meshCharts.Length, i => sizes[i] = LightmapUnwrap.Size( meshCharts[i], luxel, LightmapUnwrap.Layout ) );
				Parallel.For( 0, litInfo.Length, i => sizes[meshCharts.Length + i] = LightmapGeometry.Size( litInfo[i].Model, litInfo[i].BodyGroups, litInfo[i].LightmapLod, litInfo[i].WorldScale, luxel, LightmapUnwrap.Layout ) );

				var packed = LightmapUnwrap.ShelfPack( sizes, out var packedSize );
				if ( packedSize.x <= maxSize && packedSize.y <= maxSize && (long)packedSize.x * packedSize.y <= MaxLuxels ) (luxelSize, corners, size) = (luxel, packed, packedSize);
				else tooSmall = luxel;

				var area = sizes.Sum( x => (double)x.x * x.y );
				var estimate = luxel * MathF.Sqrt( (float)(area / room) );
				luxel = MathF.Max( 0.25f, luxelSize == float.MaxValue ? MathF.Max( estimate, tooSmall * 1.25f )
					: tooSmall == 0 ? MathF.Min( estimate, luxelSize * 0.8f )
					: MathF.Sqrt( tooSmall * luxelSize ) );
			}

			// Only the size that fits is built
			if ( luxelSize == float.MaxValue ) return;

			geometry = new LightmapGeometry.Draw[litInfo.Length][];
			Parallel.For( 0, litInfo.Length, i => geometry[i] = LightmapGeometry.Unwrap( litInfo[i].Model, litInfo[i].BodyGroups, litInfo[i].LightmapLod, litInfo[i].WorldScale, luxelSize, LightmapUnwrap.Layout ) );
		}, cancel.Token );

		// Stopped while that ran, the scene may have moved on
		cancel.Token.ThrowIfCancellationRequested();

		// Whole blocks for the compressed textures
		size = new Vector2Int( (size.x + 3) & ~3, (size.y + 3) & ~3 );

		if ( geometry is null )
			throw new InvalidOperationException( $"The scene doesn't fit a {maxSize}x{maxSize} lightmap at any luxel size." );

		// The scene changes from here: stopped short it's left with no lightmap, and the live textures go once saved
		Lightmap lightmap = null;
		var finished = false;
		using var cleanup = new Utility.DisposeAction( () =>
		{
			if ( !finished ) Clear();
			if ( lightmap is null || finished && write is null ) return;

			var live = lightmap.Textures;
			foreach ( var texture in lightmap.Probes.SelectMany( x => x.Textures ).Concat( [live.Indices, live.Strengths, live.Irradiance, live.Direction] ) )
				texture.Dispose();
		} );

		// The last bake would draw wrong at its new place
		Clear();

		// The sun first, so it keeps the first channel, then the furthest and brightest. Up to 1024 past the 255 indexed go into the irradiance
		var every = Scene.GetAll<Light>()
			.Where( x => x.SceneObject.IsValid() && (x is DirectionalLight || x.GameObject.IsStatic) )
			.OrderBy( x => x is not DirectionalLight )
			.ThenByDescending( x => x.SceneObject.Radius * x.SceneObject.Radius * x.SceneObject.LightColor.Luminance )
			.Take( 255 + 1024 )
			.ToArray();
		var (lights, extras) = (every[..Math.Min( 255, every.Length )], every[Math.Min( 255, every.Length )..]);

		// The surfaces a ray can hit, each the colour light bounces off it with and the light it gives off: its material's,
		// times the renderer's tint. A triangle's id is its place in them
		var bakeSurfaces = new List<BakeSurface>();
		var surfaceIds = new Dictionary<(Material, Color), uint>();

		uint SurfaceId( Material material, Color tint )
		{
			if ( surfaceIds.TryGetValue( (material, tint), out var surfaceId ) ) return surfaceId;

			var (albedo, emission) = MaterialColours( material );
			bakeSurfaces.Add( new BakeSurface( new Vector4( (albedo * (Vector3)tint).Clamp( 0, 1 ), 0 ), new Vector4( emission * (Vector3)tint, 0 ) ) );
			return surfaceIds[(material, tint)] = (uint)bakeSurfaces.Count - 1;
		}

		var vertices = new List<Vector3>();
		var luxels = new List<Luxel>();
		var tangents = new List<Vector4>();
		var sources = new List<int>();
		var nearest = new float[size.x * size.y];
		var slots = new int[size.x * size.y];
		Array.Fill( nearest, float.MaxValue );
		Array.Fill( slots, -1 );
		var toRasterize = new List<(BakeVertex, BakeVertex, BakeVertex)>();
		var bakeTriangles = new List<BakeTriangle>();

		void Add( Material material, Color tint, ModelRenderer.ShadowRenderType shadows, bool lit, BakeVertex[] points, int[] indices )
		{
			uint? surface = null;

			for ( int i = 0; i + 2 < indices.Length; i += 3 )
			{
				BakeVertex a = points[indices[i]], b = points[indices[i + 1]], c = points[indices[i + 2]];

				// Glass lets light through. Wound to face the way its normals do, so a ray can tell a surface's back
				if ( shadows != ModelRenderer.ShadowRenderType.Off && material?.Flags.IsTranslucent != true )
				{
					var flip = Vector3.Dot( Vector3.Cross( b.Position - a.Position, c.Position - a.Position ), a.Normal + b.Normal + c.Normal ) < 0;
					vertices.Add( a.Position );
					vertices.Add( flip ? c.Position : b.Position );
					vertices.Add( flip ? b.Position : c.Position );
					bakeTriangles.Add( new BakeTriangle( surface ??= SurfaceId( material, tint ), lit ? a.Uv : new Vector2( -1 ), flip ? c.Uv : b.Uv, flip ? b.Uv : c.Uv ) );
				}

				if ( lit ) toRasterize.Add( (a, b, c) );
			}
		}

		Layout = LightmapUnwrap.Layout;
		LuxelSize = luxelSize;

		for ( int m = 0; m < meshes.Length; m++ )
		{
			var mesh = meshes[m];
			var transform = mesh.WorldTransform;
			mesh.LightmapOffset = corners[m];
			mesh.Mesh.SetSmoothingAngle( mesh.SmoothingAngle );

			foreach ( var submesh in mesh.Mesh.Triangulate() )
				Add( submesh.Material, mesh.Color, mesh.RenderType, true, submesh.Vertices.Select( v =>
					new BakeVertex( transform.PointToWorld( v.Position ), transform.Rotation * v.Normal, WorldTangent( transform, v.Tangent ), v.LightmapUv ) ).ToArray(), submesh.Indices );
		}

		foreach ( var model in models )
		{
			// A lightmapped model has its place in the lightmap, the rest only cast shadows into it
			var l = Array.IndexOf( lit, model );
			var draws = l >= 0 ? geometry[l] : LightmapGeometry.Read( model.Model, model.BodyGroups, model.LightmapLod );
			if ( draws is null ) continue;

			var offset = l >= 0 ? (Vector2)corners[meshes.Length + l] : default;
			if ( l >= 0 ) model.LightmapOffset = offset;

			var transform = model.WorldTransform;
			var swap = LightmapGeometry.MaterialSwap( model.Model, model.MaterialGroup );

			foreach ( var draw in draws )
				Add( model.MaterialOverride ?? swap( draw.Material ), model.Tint, model.RenderType, l >= 0, draw.Vertices.Select( ( v, i ) =>
					new BakeVertex( transform.PointToWorld( v.Position ), (transform.Rotation * (v.Normal / transform.Scale)).Normal, WorldTangent( transform, v.Tangent ), (draw.Uvs?[i] ?? default) + offset ) ).ToArray(), draw.Indices );
		}

		// Placing luxels and building the BVH don't touch each other's data, so they run at once
		var rasterized = System.Threading.Tasks.Task.Run( () =>
		{
			// A chart under a luxel across has no area in the lightmap, so it's lit from its triangles in space
			var thin = new List<(BakeVertex A, BakeVertex B, BakeVertex C)>();

			foreach ( var (a, b, c) in toRasterize )
			{
				if ( a.Uv.y == b.Uv.y && b.Uv.y == c.Uv.y ) thin.Add( (a, b, c) );
				else Rasterize( a, b, c, size, nearest, slots, luxels, tangents, sources );
			}

			// The first to claim a luxel keeps it, so the largest triangle of a chart owns it
			thin.Sort( ( x, y ) => Vector3.Cross( y.B.Position - y.A.Position, y.C.Position - y.A.Position ).LengthSquared
				.CompareTo( Vector3.Cross( x.B.Position - x.A.Position, x.C.Position - x.A.Position ).LengthSquared ) );

			foreach ( var (a, b, c) in thin )
				RasterizeThin( a, b, c, luxelSize, size, nearest, slots, luxels, tangents, sources );
		}, cancel.Token );
		using var bvh = await System.Threading.Tasks.Task.Run( () => new Bvh( CollectionsMarshal.AsSpan( vertices ) ), cancel.Token );
		await rasterized;
		cancel.Token.ThrowIfCancellationRequested();

		if ( luxels.Count == 0 ) throw new InvalidOperationException( "Nothing in the scene has a surface to lightmap." );

		// A probe is six luxels in one place, facing along each axis
		var surfaces = luxels.Count;
		// Into the scene's probe volumes, or a new one around what was lightmapped
		var volumes = Scene.GetAll<LightProbeVolume>().ToList();
		if ( volumes.Count == 0 )
		{
			volumes.Add( new GameObject( Scene, true, "Light Probes" ).Components.Create<LightProbeVolume>() );
			FittedProbes = volumes[0].Id;
		}

		// The one a bake made is fitted again each bake, the scene may have grown
		if ( Scene.Directory.FindComponentByGuid( FittedProbes ) is LightProbeVolume fitted )
		{
			fitted.WorldTransform = global::Transform.Zero;
			fitted.Bounds = BBox.FromPoints( luxels.Select( x => x.Position ) ).Grow( ProbeSpacing );
		}

		// And for the fog, the box around every fog volume's corners, which VolumetricFog maps a baked fog texture over
		var grids = volumes.Select( x => (Volume: x, x.Bounds, Place: x.WorldTransform.WithScale( 1 )) ).ToList();
		var fogCorners = Scene.GetAll<VolumetricFogVolume>().SelectMany( x => x.Bounds.Corners.Select( c => x.WorldPosition + x.WorldRotation * c ) ).ToArray();
		if ( BakeFog && fogCorners.Length > 0 )
			grids.Add( (null, BBox.FromPoints( fogCorners ), global::Transform.Zero) );
		// Smallest first: each grid gets at most an even share of the probes left, and what it leaves goes to bigger ones
		grids.Sort( ( a, b ) => a.Bounds.Volume.CompareTo( b.Bounds.Volume ) );

		// Each grid's volume, none for the fog's, how many probes it is each way and its first luxel
		var probeSets = new (LightProbeVolume Volume, Vector3Int Size, int First)[grids.Count];

		for ( int v = 0; v < grids.Count; v++ )
		{
			var (volume, bounds, place) = grids[v];
			var probeSize = GetProbeGridSize( bounds.Size, volume is null, luxels.Count, grids.Count - v );
			var count = probeSize.x * probeSize.y * probeSize.z;
			probeSets[v] = (volume, probeSize, luxels.Count);

			for ( int p = 0; p < count; p++ )
			{
				var cell = new Vector3( p % probeSize.x, p / probeSize.x % probeSize.y, p / (probeSize.x * probeSize.y) ) + 0.5f;
				var position = place.PointToWorld( bounds.Mins + bounds.Size * cell / probeSize );

				foreach ( var axis in ProbeAxes )
					luxels.Add( new Luxel { Position = position, Normal = axis } );
			}
		}

		// Whole thread groups of 64, so every thread has a luxel and reaches the shader's group sync
		while ( luxels.Count % 64 != 0 ) luxels.Add( luxels[^1] );
		var placed = luxels.ToArray();

		// Padding takes the luxel inside the face beside it. Lit on the edge itself, its rays slip past the corner
		var froms = Enumerable.Range( 0, surfaces ).Select( i => sources[i] >= 0 && nearest[sources[i]] == 0 ? slots[sources[i]] : i ).ToArray();
		var lightmapped = lit.Where( ( x, i ) => geometry[i] is not null ).ToArray();

		using var luxelBuffer = new GpuBuffer<Luxel>( placed.Length );
		using var lightBuffer = new GpuBuffer( Math.Max( 1, every.Length ), GpuLightSize );
		using var bakeLightBuffer = new GpuBuffer<BakeLight>( Math.Max( 1, every.Length ) );
		using var strengthBuffer = new GpuBuffer<Vector4>( placed.Length );
		using var irradianceBuffer = new GpuBuffer<Vector4>( placed.Length );
		using var directionBuffer = new GpuBuffer<Vector4>( placed.Length );
		using var indexBuffer = new GpuBuffer<uint>( placed.Length );
		using var spreadBuffer = new GpuBuffer<Vector4>( placed.Length );

		// A layer of every luxel for each bounce, 16 bytes a luxel. Halve them to 8 if big lightmaps run out of memory
		using var bounceBuffer = new GpuBuffer<Vector4>( placed.Length * Math.Max( 1, Bounces ) );
		using var surfaceBuffer = new GpuBuffer<BakeSurface>( Math.Max( 1, bakeSurfaces.Count ) );
		using var triangleBuffer = new GpuBuffer<BakeTriangle>( Math.Max( 1, bakeTriangles.Count ) );
		using var slotBuffer = new GpuBuffer<int>( slots.Length );
		if ( bakeTriangles.Count > 0 ) triangleBuffer.SetData( CollectionsMarshal.AsSpan( bakeTriangles ) );
		slotBuffer.SetData( slots.AsSpan() );
		using var fromBuffer = new GpuBuffer<int>( surfaces );
		using var tangentBuffer = new GpuBuffer<Vector4>( surfaces );
		fromBuffer.SetData( froms.AsSpan() );
		tangentBuffer.SetData( CollectionsMarshal.AsSpan( tangents ) );

		luxelBuffer.SetData( placed.AsSpan() );
		strengthBuffer.Clear();
		irradianceBuffer.Clear();
		directionBuffer.Clear();
		spreadBuffer.Clear();
		bounceBuffer.Clear();

		if ( bakeSurfaces.Count > 0 )
			surfaceBuffer.SetData( CollectionsMarshal.AsSpan( bakeSurfaces ) );

		// A luxel holds four lights, the sun one of them. Past that two share a channel and only the stronger shows
		var crowded = every.Length > 0 ? PackLights( every, lights.Length, lightBuffer, bakeLightBuffer ) : 0;

		// Around every luxel and surface, wider by what Prepare moves a luxel out. A point outside loops over every light
		var grid = BuildLightGrid( every.Select( x => x is DirectionalLight ? (Vector3.Zero, float.PositiveInfinity) : (x.SceneObject.Position, x.SceneObject.Radius + 1.0f) ).ToArray(),
			BBox.FromPoints( vertices.Concat( placed.Select( x => x.Position ) ), luxelSize * 4 ) );
		using var lightCellBuffer = new GpuBuffer<int>( grid.Starts.Length );
		lightCellBuffer.SetData( grid.Starts.AsSpan() );
		using var lightListBuffer = new GpuBuffer<int>( Math.Max( 1, grid.Lights.Length ) );
		if ( grid.Lights.Length > 0 ) lightListBuffer.SetData( grid.Lights.AsSpan() );

		var shader = new ComputeShader( "shaders/passes/lighting/lightmap_bake_cs.shader" );
		var attributes = shader.Attributes;
		bvh.Bind( attributes );
		attributes.Set( "Luxels", luxelBuffer );
		attributes.Set( "Lights", lightBuffer );
		attributes.Set( "BakeLights", bakeLightBuffer );
		attributes.Set( "LightCells", lightCellBuffer );
		attributes.Set( "LightList", lightListBuffer );
		attributes.Set( "LightGridMin", grid.Min );
		attributes.Set( "LightGridCell", grid.Cell );
		attributes.Set( "LightGridSize", grid.Size );
		attributes.Set( "OutStrengths", strengthBuffer );
		attributes.Set( "OutIrradiance", irradianceBuffer );
		attributes.Set( "OutDirection", directionBuffer );
		attributes.Set( "Surfaces", surfaceBuffer );
		attributes.Set( "OcclusionDistance", AmbientOcclusion );
		attributes.Set( "OutIndices", indexBuffer );
		attributes.Set( "OutSpread", spreadBuffer );
		attributes.Set( "OutBounces", bounceBuffer );
		attributes.Set( "Bounces", Bounces );
		attributes.Set( "LuxelCount", placed.Length );
		attributes.Set( "LightCount", lights.Length );
		attributes.Set( "LightTotal", every.Length );
		attributes.Set( "Triangles", triangleBuffer );
		attributes.Set( "Slots", slotBuffer );
		attributes.Set( "LightmapWidth", size.x );
		attributes.Set( "LightmapHeight", size.y );
		attributes.Set( "Froms", fromBuffer );
		attributes.Set( "Tangents", tangentBuffer );

		// A sky with no cube texture (a procedural one) lights nothing. Render the sky into a cube when one needs baking
		var (skyTexture, skyTint, skyRotation) = ResolveSky();
		using var noSky = skyTexture is not null ? null : Texture.CreateCube( 1, 1 ).WithData( new byte[24] ).Finish();

		attributes.Set( "SkyTexture", skyTexture ?? noSky );
		attributes.Set( "SkyTint", skyTint );
		attributes.Set( "SkyForward", skyRotation * Vector3.Forward );
		attributes.Set( "SkyLeft", skyRotation * Vector3.Left );
		attributes.Set( "SkyUp", skyRotation * Vector3.Up );
		attributes.Set( "SkyAmbient", (Vector4)Scene.SceneWorld.AmbientLightColor );

		// Once, what's the same every pass. A luxel under another surface would bake black, or lit from its far side, and
		// bleed out along the join, so it moves out to that surface's open side. Then where in each luxel it can be lit
		// from, and the lights in its channels
		attributes.SetCombo( "D_STAGE", 2 );
		attributes.Set( "LuxelSize", luxelSize );

		// Dispatches past the 2s Windows driver timeout lose the device, so go in small pieces, reading back to wait for each
		var gpuSync = new Vector4[1];
		for ( int i = 0; i < placed.Length; i += 1 << 18 )
		{
			attributes.Set( "LuxelOffset", i );
			shader.Dispatch( Math.Min( 1 << 18, placed.Length - i ), 1, 1 );
			strengthBuffer.GetData( gpuSync.AsSpan() );
		}

		// A luxel's lights never change from here, so their textures are made now, as the bytes they're saved as
		var indices = new uint[placed.Length];
		indexBuffer.GetData( indices.AsSpan() );
		var texels = new uint[size.x * size.y];
		Array.Fill( texels, uint.MaxValue );
		for ( int i = 0; i < surfaces; i++ ) texels[(placed[i].Pixel >> 16) * size.x + (placed[i].Pixel & 0xFFFF)] = indices[froms[i]];

		// The rest the bake writes into as it traces. Half floats, the shader can't write a UAV of bytes
		Texture Live( float x, float y, float z, float w )
		{
			var filled = new byte[size.x * size.y * 8];
			MemoryMarshal.Cast<byte, (Half, Half, Half, Half)>( filled.AsSpan() ).Fill( ((Half)x, (Half)y, (Half)z, (Half)w) );
			return Texture.Create( size.x, size.y, ImageFormat.RGBA16161616F ).WithUAVBinding().WithData( filled ).Finish();
		}

		Texture LiveVolume( Vector3Int cells, int depth ) => Texture.CreateVolume( cells.x, cells.y, depth, ImageFormat.RGBA16161616F ).WithUAVBinding().WithData( new byte[cells.x * cells.y * depth * 8] ).Finish();
		Texture[] ProbeTextures( Vector3Int cells, int first ) => [LiveVolume( cells, cells.z * 6 ),
			Texture.CreateVolume( cells.x, cells.y, cells.z, ImageFormat.RGBA8888 ).WithData( MemoryMarshal.AsBytes( Enumerable.Range( 0, cells.x * cells.y * cells.z ).Select( p => indices[first + p * 6] ).ToArray().AsSpan() ).ToArray() ).Finish(),
			LiveVolume( cells, cells.z )];

		// No direction, all of it ambient and open
		lightmap = new Lightmap( new LightmapTextures( Texture.Create( size.x, size.y, ImageFormat.RGBA8888 ).WithData<uint>( texels ).Finish(), Live( 0, 0, 0, 0 ), Live( 0, 0, 0, 0 ), Live( 128 / 255f, 128 / 255f, 1, 1 ) ),
			lights, extras, probeSets.Select( x => (x.Volume, x.Volume is null ? [LiveVolume( x.Size, x.Size.z )] : ProbeTextures( x.Size, x.First )) ).ToArray() );

		attributes.Set( "LiveStrengths", lightmap.Textures.Strengths );
		attributes.Set( "LiveIrradiance", lightmap.Textures.Irradiance );
		attributes.Set( "LiveDirection", lightmap.Textures.Direction );
		await Apply( lightmap, null );

		attributes.SetCombo( "D_STAGE", 0 );

		var previewed = System.Diagnostics.Stopwatch.StartNew();

		// Luxels traced a frame: more while the main thread waits under 16ms on the GPU, fewer when it waits more, and fast past 100ms
		var budget = 1 << 14;
		var gpu = new System.Diagnostics.Stopwatch();
		int pass = 0, next = 0;

		// What's traced so far into the textures, every luxel each time
		void Resolve()
		{
			attributes.Set( "Pass", pass );
			attributes.Set( "LuxelOffset", next );
			attributes.SetCombo( "D_STAGE", 1 );
			shader.Dispatch( surfaces, 1, 1 );

			for ( int i = 0; i < probeSets.Length; i++ )
			{
				var (volume, cells, first) = probeSets[i];
				var made = lightmap.Probes[i].Textures;
				attributes.SetCombo( "D_STAGE", volume is null ? 4 : 3 );
				attributes.Set( "ProbeFirst", first );
				attributes.Set( "ProbeSize", cells );
				attributes.Set( volume is null ? "LiveFog" : "LiveProbes", made[0] );
				if ( volume is not null ) attributes.Set( "LiveProbeStrengths", made[2] );
				shader.Dispatch( cells.x * cells.y * cells.z, 1, 1 );
			}

			attributes.SetCombo( "D_STAGE", 0 );
		}

		Report( "Tracing", 0 );
		while ( pass < (int)Quality )
		{
			var previousPass = pass;
			gpu.Restart();
			for ( var traced = 0; traced < budget && pass < (int)Quality; )
			{
				var count = Math.Min( budget - traced, placed.Length - next );
				attributes.Set( "Pass", pass );
				attributes.Set( "LuxelOffset", next );
				shader.Dispatch( count, 1, 1 );

				traced += count;
				next += count;
				if ( next < placed.Length ) continue;
				next = 0;
				pass++;
			}

			strengthBuffer.GetData( gpuSync.AsSpan() );
			gpu.Stop();

			if ( pass != previousPass )
				Report( $"Tracing · {pass:n0} of {(int)Quality:n0} passes", pass );

			// Not Component.Task, which waits on scene time
			await System.Threading.Tasks.Task.Delay( 1, cancel.Token );
			var scale = gpu.Elapsed.TotalMilliseconds > 100 ? 0.5f : gpu.Elapsed.TotalMilliseconds > 16 ? 0.7f : 1.25f;
			budget = Math.Clamp( (int)(budget * scale), 1 << 12, 1 << 22 ) & ~63;

			// Four times a second is live enough
			if ( previewed.ElapsedMilliseconds < 250 ) continue;
			previewed.Restart();
			Resolve();
		}

		var strengths = new Vector4[placed.Length];
		strengthBuffer.GetData( strengths.AsSpan() );

		if ( Denoise )
		{
			Report( "Denoising", pass );
			var irradiance = new Vector4[placed.Length];
			var direction = new Vector4[placed.Length];
			var spread = new Vector4[placed.Length];
			irradianceBuffer.GetData( irradiance.AsSpan() );
			directionBuffer.GetData( direction.AsSpan() );
			spreadBuffer.GetData( spread.AsSpan() );

			await System.Threading.Tasks.Task.Run( () => Blur( size, slots, nearest, placed, surfaces, luxelSize, pass, irradiance, direction, indices, strengths, spread ), cancel.Token );
			cancel.Token.ThrowIfCancellationRequested();

			irradianceBuffer.SetData( irradiance.AsSpan() );
			directionBuffer.SetData( direction.AsSpan() );
		}

		// The baked fog has no light colour to scale it at runtime, so its own takes the scale
		var scales = NormalizeStrengths( strengths, indices, lights.Select( x => { var c = x.SceneObject.LightColor; return MathF.Max( c.r, MathF.Max( c.g, c.b ) ); } ).ToArray(), pass );
		var packedLights = new BakeLight[Math.Max( 1, lights.Length )];
		bakeLightBuffer.GetData( packedLights.AsSpan() );
		for ( int l = 0; l < lights.Length; l++ )
		{
			lights[l].BakeLightIndexScale = scales[l];
			packedLights[l].Fog *= scales[l];
		}

		strengthBuffer.SetData( strengths.AsSpan() );
		bakeLightBuffer.SetData( packedLights.AsSpan() );
		Resolve();
		Report( "Saving textures", pass );
		await Apply( lightmap, write, cancel.Token );
		finished = true;

		// Saved since it started, the scene would be skipped by the next save. Not an edit, or a compile running it would abort
		Scene.Editor?.MarkBakeReferencesChanged();

		if ( crowded > 0 )
			Log.Warning( $"Lightmap: more than four baked lights reach the same place, the sun counted. Make some of them dynamic, shrink their radius or move them apart." );
		Log.Info( $"Traced a {size.x}x{size.y} lightmap: {surfaces:n0} luxels of {luxelSize:0.##} units, {probeSets.Sum( x => x.Size.x * x.Size.y * x.Size.z ):n0} probes, {meshes.Length} meshes, {lightmapped.Length} of {models.Length} models, {lights.Length} lights, {vertices.Count / 3:n0} triangles, {timer.Elapsed.TotalSeconds:0.0}s" );
	}

	/// <summary>
	/// Resolve the visible 2D sky cube texture, tint and world rotation, using the active 3D skybox world when present.
	/// </summary>
	internal (Texture Texture, Vector3 Tint, Rotation Rotation) ResolveSky()
	{
		var world = Scene?.SceneWorld;
		if ( !world.IsValid() ) return (null, Vector3.Zero, Rotation.Identity);

		var skybox = world.GetRenderingSkybox();
		var sky = skybox is not null ? skybox.SkyboxWorld.GetSky() : world.GetSky();
		var texture = sky?.Material?.GetTexture( "g_tSkyTexture" );
		if ( !texture.IsValid() || texture.IsError || !texture.Desc.IsCube )
			return (null, Vector3.Zero, Rotation.Identity);

		var rotation = skybox is not null ? skybox.Rotation * sky.Transform.Rotation : sky.Transform.Rotation;
		return (texture, new Vector3( sky.SkyTint.r, sky.SkyTint.g, sky.SkyTint.b ), rotation);
	}

	static readonly Vector3[] ProbeAxes = [Vector3.Forward, Vector3.Left, Vector3.Up, Vector3.Backward, Vector3.Right, Vector3.Down];

	internal Vector3Int GetProbeGridSize( Vector3 extent, bool fog, int placedLuxels, int grids = 1 )
	{
		// Fit whole cells so adjacent probes are at least ProbeSpacing units apart.
		var cells = extent / ProbeSpacing;
		const int maxVolumeDimension = 2048;
		var layers = fog ? 1 : ProbeAxes.Length;
		if ( !cells.IsFinite )
			throw new InvalidOperationException( "The probe volume bounds are not finite." );

		// The resolve dispatch has 64 probes per group. Tracing needs six luxels per probe, including fog, shared with the grids still to size.
		var budget = Math.Min( 65535L * 64, (MaxLuxels - placedLuxels) / ProbeAxes.Length / grids );
		if ( budget < 1 )
			throw new InvalidOperationException( "The lightmap leaves no room for light probes. Lower the Size or raise the luxel size." );

		// Too big for the texture or the trace buffer: spread the same bounds over fewer probes, as Hammer caps a volume's cells
		var limit = new Vector3( maxVolumeDimension, maxVolumeDimension, maxVolumeDimension / layers );
		var fitted = Vector3.Clamp( cells, 1, limit );
		var size = (Vector3Int)fitted;
		for ( var scale = 0.99f; (long)size.x * size.y * size.z > budget; scale *= 0.99f )
			size = (Vector3Int)Vector3.Max( fitted * scale, 1 );

		if ( size != (Vector3Int)Vector3.Clamp( cells, 1, limit + 1 ) )
			Log.Warning( $"Lightmap: too many light probes at a spacing of {ProbeSpacing} units, using {size.x}x{size.y}x{size.z}. Raise Probe Spacing or shrink the volume to choose." );

		return size;
	}

	// The sun's radius in radians at no shadow hardness, about 5 degrees across
	const float MaxSunSize = 0.045f;

	/// <summary>
	/// Upload the lights as the renderer packs them, with the lightmap channel each one writes to. Returns how many
	/// had to share a channel with a light they overlap.
	/// </summary>
	static int PackLights( Light[] lights, int indexed, GpuBuffer lightBuffer, GpuBuffer<BakeLight> bakeLightBuffer )
	{
		var packed = new Borealis.Features.LightBinnerFeature.GpuLight[lights.Length];
		var bakeLights = new BakeLight[lights.Length];
		var channels = new int[lights.Length];
		var crowded = 0;

		{
			for ( int i = 0; i < lights.Length; i++ )
			{
				// How far into this light's reach each channel's lights come. It takes the first free channel, or shares the
				// one it clashes with least
				// Reach is a sphere, so lights that never light the same surface can still clash. Count the luxels they share to fix that
				var clash = new float[4];
				for ( int j = 0; j < i && i < indexed; j++ )
					clash[channels[j]] = MathF.Max( clash[channels[j]], Overlap( lights[i], lights[j] ) );

				channels[i] = Array.IndexOf( clash, clash.Min() );
				if ( clash[channels[i]] > 0 ) crowded++;

				// Over 4 pi, the phase function a light's fog goes through averages out
				var colour = lights[i].SceneObject.LightColor;
				var fog = lights[i].FogMode == Light.FogInfluence.Disabled ? Vector3.Zero : new Vector3( colour.r, colour.g, colour.b ) * lights[i].FogStrength / (4 * MathF.PI);

				// As the light binner packs it, so the bake reads what the renderer lights with
				LightPacking.Pack( lights[i].SceneObject, out packed[i], out _, out _ );

				// The binner gives a spot light's cookie its index (LightBinnerFeature.PackLights): the bake samples it there too
				packed[i].Flags &= ~Borealis.Features.LightBinnerFeature.LightCookieEnabled;
				packed[i].LightCookieTextureIndex = 0xFFFFFFFF;
				if ( lights[i].SceneObject is SceneSpotLight { LightCookie: { } cookie } && cookie.IsValid() && !cookie.IsError )
				{
					packed[i].LightCookieTextureIndex = (uint)cookie.Index + 1; // Its sRGB view, as the binner's
					packed[i].Flags |= Borealis.Features.LightBinnerFeature.LightCookieEnabled;
				}
				bakeLights[i] = new BakeLight { ToSun = -lights[i].WorldRotation.Forward, Channel = (uint)channels[i], Fog = fog, SunSize = MaxSunSize * (1.0f - Math.Clamp( lights[i].ShadowHardness, 0.0f, 1.0f )), NoShadows = lights[i].Shadows ? 0u : 1u };
			}
		}

		lightBuffer.SetData<byte>( MemoryMarshal.AsBytes( packed.AsSpan() ) );
		bakeLightBuffer.SetData( bakeLights.AsSpan() );
		return crowded;
	}

	const float MostBakedLight = 10.0f;

	// Divide each light's strengths by its scale so they fill 0 to 1 as Hammer does, capped so a bright light's faint reach keeps 8 bits
	internal static float[] NormalizeStrengths( Vector4[] strengths, uint[] indices, float[] brightness, int samples )
	{
		var lights = brightness.Length;
		var scales = new float[lights];
		for ( int i = 0; i < strengths.Length; i++ )
		{
			for ( int c = 0; c < 4; c++ )
			{
				var light = (int)((indices[i] >> (c * 8)) & 0xFF);
				if ( light < lights ) scales[light] = MathF.Max( scales[light], strengths[i][c] );
			}
		}

		for ( int l = 0; l < lights; l++ )
			scales[l] = scales[l] > 0.0f ? MathF.Min( scales[l] / samples, MostBakedLight / MathF.Max( brightness[l], 1e-6f ) ) : 1.0f;

		for ( int i = 0; i < strengths.Length; i++ )
		{
			for ( int c = 0; c < 4; c++ )
			{
				var light = (int)((indices[i] >> (c * 8)) & 0xFF);
				if ( light < lights ) strengths[i][c] = MathF.Min( strengths[i][c] / scales[light], samples );
			}
		}

		return scales;
	}

	// A grid of 32 cells along the bake's longest side, each with the lights whose reach overlaps it: Lights[Starts[cell]..Starts[cell + 1]]
	internal readonly record struct LightGrid( Vector3 Min, float Cell, Vector3Int Size, int[] Starts, int[] Lights );

	internal static LightGrid BuildLightGrid( (Vector3 Center, float Radius)[] reaches, BBox bounds )
	{
		var cell = MathF.Max( MathF.Max( bounds.Size.x, MathF.Max( bounds.Size.y, bounds.Size.z ) ) / 32, 1.0f );
		Vector3Int CellOf( Vector3 p ) => new( (int)MathF.Floor( (p.x - bounds.Mins.x) / cell ), (int)MathF.Floor( (p.y - bounds.Mins.y) / cell ), (int)MathF.Floor( (p.z - bounds.Mins.z) / cell ) );
		var size = new Vector3Int( Math.Max( 1, (int)MathF.Ceiling( bounds.Size.x / cell ) ), Math.Max( 1, (int)MathF.Ceiling( bounds.Size.y / cell ) ), Math.Max( 1, (int)MathF.Ceiling( bounds.Size.z / cell ) ) );
		var cells = new List<int>[size.x * size.y * size.z];

		// The int casts saturate, so the sun's infinite reach covers every cell
		for ( int r = 0; r < reaches.Length; r++ )
		{
			var lo = Vector3Int.Max( CellOf( reaches[r].Center - new Vector3( reaches[r].Radius ) ), 0 );
			var hi = Vector3Int.Min( CellOf( reaches[r].Center + new Vector3( reaches[r].Radius ) ), size - 1 );
			for ( int z = lo.z; z <= hi.z; z++ )
				for ( int y = lo.y; y <= hi.y; y++ )
					for ( int x = lo.x; x <= hi.x; x++ )
						(cells[(z * size.y + y) * size.x + x] ??= []).Add( r );
		}

		var starts = new int[cells.Length + 1];
		for ( int c = 0; c < cells.Length; c++ ) starts[c + 1] = starts[c] + (cells[c]?.Count ?? 0);
		return new LightGrid( bounds.Mins, cell, size, starts, cells.SelectMany( x => x ?? [] ).ToArray() );
	}

	// How far two lights' reaches run into each other, 0 if they don't
	static float Overlap( Light a, Light b )
	{
		if ( a is DirectionalLight || b is DirectionalLight ) return float.MaxValue;
		return MathF.Max( 0, a.SceneObject.Radius + b.SceneObject.Radius - a.WorldPosition.Distance( b.WorldPosition ) );
	}

	/// <summary>
	/// A material's colour, the average of its first texture times its tints, and the light its self illumination gives off.
	/// </summary>
	static (Vector3 Albedo, Vector3 Emission) MaterialColours( Material material )
	{
		var colour = new Vector3( 0x80 / 255.0f );
		var emission = Vector3.Zero;
		if ( material is null ) return (colour, emission);

		try
		{
			colour = (Average( material.FirstTexture ) ?? colour) * Tint( material, "g_flTintColor" ) * Tint( material, "g_vColorTint" );

		}
		catch ( Exception e )
		{
			// It bounces grey rather than stopping the bake
			Log.Warning( $"Lightmap bake couldn't read {material.Name}'s colour: {e.Message}" );
		}

		return (colour, emission);
	}

	// Unset parameters read as zero, which no tint is
	static Vector3 Tint( Material material, string name )
	{
		var tint = material.GetVector4( name );
		return tint.x > 0 || tint.y > 0 || tint.z > 0 ? new Vector3( tint.x, tint.y, tint.z ) : Vector3.One;
	}

	// A texture's colour: the smallest mip that's streamed in, which Mips counts past
	static Vector3? Average( Texture texture )
	{
		if ( !texture.IsValid() || texture.IsError ) return null;

		var smallest = texture.GetPixels( texture.Mips - 1 );
		if ( smallest is not { Length: > 0 } ) return null;

		return new Vector3( Linear( smallest.Average( x => x.r ) ), Linear( smallest.Average( x => x.g ) ), Linear( smallest.Average( x => x.b ) ) );

		static float Linear( double srgb ) => MathF.Pow( (float)srgb / 255.0f, 2.2f );
	}

	static Vector4 WorldTangent( Transform transform, Vector4 tangent ) => new( transform.Rotation * (new Vector3( tangent.x, tangent.y, tangent.z ) * transform.Scale), tangent.w );

	static readonly float[] blurKernel = [1, 4, 6, 4, 1];

	/// <summary>
	/// Smooth each luxel's indirect light and soft shadows with pairs of luxels either side of it on the same surface: inside
	/// a face, facing the same way, near its plane and no further off in the world than in the lightmap. A neighbour counts
	/// when it differs by no more than the two luxels' own noise explains, measured from the spread of their samples, and
	/// for less if it's the noisier. So a noisy bake is smoothed a lot, a clean one hardly at all, and edges that are
	/// really there stay. It's done three times, 1, 2 then 4 luxels apart.
	/// </summary>
	static void Blur( Vector2Int size, int[] slots, float[] nearest, Luxel[] luxels, int surfaces, float luxelSize, int samples, Vector4[] irradiance, Vector4[] direction, uint[] indices, Vector4[] strengths, Vector4[] strengthsSquared )
	{
		// How far off each luxel's summed light and shadows could be by chance: a sum of squares less the square of the sum
		var lightNoise = new float[surfaces];
		var shadowNoise = new float[surfaces];

		Parallel.For( 0, surfaces, i =>
		{
			var s = strengthsSquared[i];
			lightNoise[i] = MathF.Max( 0, direction[i].w - Brightness( irradiance[i] ) * Brightness( irradiance[i] ) / samples );
			shadowNoise[i] = MathF.Max( 0, s.x + s.y + s.z + s.w - strengths[i].LengthSquared / samples );
		} );

		var irradianceBefore = new Vector4[irradiance.Length];
		var directionBefore = new Vector4[direction.Length];
		var strengthsBefore = new Vector4[strengths.Length];
		var lightNoiseBefore = new float[surfaces];
		var shadowNoiseBefore = new float[surfaces];

		for ( int step = 1; step <= 4; step *= 2 )
		{
			irradiance.CopyTo( irradianceBefore, 0 );
			direction.CopyTo( directionBefore, 0 );
			strengths.CopyTo( strengthsBefore, 0 );
			lightNoise.CopyTo( lightNoiseBefore, 0 );
			shadowNoise.CopyTo( shadowNoiseBefore, 0 );

			Parallel.For( 0, surfaces, i =>
			{
				var luxel = luxels[i];
				var (x, y) = ((int)(luxel.Pixel & 0xFFFF), (int)(luxel.Pixel >> 16));
				var centre = blurKernel[2] * blurKernel[2];
				var (light, towards, total, lightSpread) = (irradianceBefore[i] * centre, directionBefore[i] * centre, centre, lightNoiseBefore[i] * centre * centre);
				var (shadow, shadowTotal, shadowSpread) = (strengthsBefore[i] * centre, centre, shadowNoiseBefore[i] * centre * centre);
				var brightness = Brightness( irradianceBefore[i] );

				int Near( int nx, int ny )
				{
					if ( nx < 0 || ny < 0 || nx >= size.x || ny >= size.y ) return -1;

					var n = slots[ny * size.x + nx];
					if ( n < 0 || nearest[ny * size.x + nx] > 0 ) return -1;

					var offset = luxels[n].Position - luxel.Position;
					if ( Vector3.Dot( luxels[n].Normal, luxel.Normal ) < 0.9f ) return -1;
					if ( MathF.Abs( Vector3.Dot( offset, luxel.Normal ) ) > luxelSize * 0.5f * step || offset.Length > luxelSize * 4 * step ) return -1;
					return n;
				}

				// In pairs either side of it. With one side only, a chart's edge takes on the light further in and its seam shows
				for ( int k = 13; k < 25; k++ )
				{
					var (dx, dy) = ((k % 5 - 2) * step, (k / 5 - 2) * step);
					var (a, b) = (Near( x + dx, y + dy ), Near( x - dx, y - dy ));
					if ( a < 0 || b < 0 ) continue;

					var weight = blurKernel[k % 5] * blurKernel[k / 5];
					for ( int side = 0; side < 2; side++ )
					{
						var n = side == 0 ? a : b;
						var difference = Brightness( irradianceBefore[n] ) - brightness;
						var w = weight * Trust( difference * difference, lightNoiseBefore[i], lightNoiseBefore[n] );
						light += irradianceBefore[n] * w;
						towards += directionBefore[n] * w;
						lightSpread += lightNoiseBefore[n] * w * w;
						total += w;

						// Only between luxels the same lights reach, each channel is a different one
						if ( indices[n] != indices[i] ) continue;
						w = weight * Trust( (strengthsBefore[n] - strengthsBefore[i]).LengthSquared, shadowNoiseBefore[i], shadowNoiseBefore[n] );
						shadow += strengthsBefore[n] * w;
						shadowSpread += shadowNoiseBefore[n] * w * w;
						shadowTotal += w;
					}
				}

				irradiance[i] = light / total;
				direction[i] = towards / total;
				strengths[i] = shadow / shadowTotal;
				lightNoise[i] = lightSpread / (total * total);
				shadowNoise[i] = shadowSpread / (shadowTotal * shadowTotal);
			} );
		}
	}

	// How many times the noise two luxels could differ by, squared, before they stop counting as the same
	const float NoiseTolerance = 4;

	static float Brightness( Vector4 v ) => v.x * 0.2126f + v.y * 0.7152f + v.z * 0.0722f;

	// How much a neighbour counts: fully when it differs by no more than the two's noise explains, and less if it's the noisier
	static float Trust( float differenceSquared, float noise, float neighbourNoise ) =>
		MathF.Exp( -differenceSquared / (NoiseTolerance * (noise + neighbourNoise) + 1e-12f) ) * MathF.Min( 1, (noise + 1e-12f) / (neighbourNoise + 1e-12f) );

	/// <summary>
	/// Give every luxel a triangle covers, or is near enough to be filtered with, a place on it to be lit from.
	/// </summary>
	static void Rasterize( BakeVertex a, BakeVertex b, BakeVertex c, Vector2Int size, float[] nearest, int[] slots, List<Luxel> luxels, List<Vector4> tangents, List<int> sources )
	{
		var (pa, na, ta, ua) = a;
		var (pb, nb, tb, ub) = b;
		var (pc, nc, tc, uc) = c;
		var area = (ub.x - ua.x) * (uc.y - ua.y) - (uc.x - ua.x) * (ub.y - ua.y);
		if ( MathF.Abs( area ) < 1e-6f ) return;

		// How far the surface moves for a luxel across and a luxel down
		var du = ((pb - pa) * (uc.y - ua.y) - (pc - pa) * (ub.y - ua.y)) / area;
		var dv = ((pc - pa) * (ub.x - ua.x) - (pb - pa) * (uc.x - ua.x)) / area;

		var mins = Vector2.Min( ua, Vector2.Min( ub, uc ) );
		var maxs = Vector2.Max( ua, Vector2.Max( ub, uc ) );
		var x0 = Math.Max( 0, (int)MathF.Floor( mins.x - Reach ) );
		var y0 = Math.Max( 0, (int)MathF.Floor( mins.y - Reach ) );
		var x1 = Math.Min( size.x - 1, (int)MathF.Floor( maxs.x + Reach ) );
		var y1 = Math.Min( size.y - 1, (int)MathF.Floor( maxs.y + Reach ) );

		for ( int y = y0; y <= y1; y++ )
		{
			for ( int x = x0; x <= x1; x++ )
			{
				var pixel = y * size.x + x;
				if ( nearest[pixel] == 0 ) continue;

				var centre = new Vector2( x + 0.5f, y + 0.5f );
				var weights = ClosestWeights( centre, ua, ub, uc, area, out var distance );
				if ( distance >= Reach || distance >= nearest[pixel] ) continue;

				nearest[pixel] = distance;

				// Padding: the luxel a little way into the triangle from here
				var source = -1;
				if ( distance > 0 )
				{
					var closest = ua * weights.x + ub * weights.y + uc * weights.z;
					var inside = closest + (closest - centre) / distance * 0.75f;
					var sx = (int)MathF.Floor( inside.x );
					var sy = (int)MathF.Floor( inside.y );
					if ( sx >= 0 && sy >= 0 && sx < size.x && sy < size.y ) source = sy * size.x + sx;
				}

				var luxel = new Luxel
				{
					Position = pa * weights.x + pb * weights.y + pc * weights.z,
					Normal = (na * weights.x + nb * weights.y + nc * weights.z).Normal,
					Du = du,
					Dv = dv,
					Pixel = (uint)(x | y << 16),
				};

				var tangent = ta * weights.x + tb * weights.y + tc * weights.z;
				Store( pixel, luxel, tangent, source, slots, luxels, tangents, sources );
			}
		}
	}

	static void Store( int pixel, Luxel luxel, Vector4 tangent, int source, int[] slots, List<Luxel> luxels, List<Vector4> tangents, List<int> sources )
	{
		if ( slots[pixel] < 0 )
		{
			slots[pixel] = luxels.Count;
			luxels.Add( luxel );
			tangents.Add( tangent );
			sources.Add( source );
		}
		else
		{
			luxels[slots[pixel]] = luxel;
			tangents[slots[pixel]] = tangent;
			sources[slots[pixel]] = source;
		}
	}

	/// <summary>
	/// Give a triangle of a chart one luxel high, or one luxel in all, its luxels. The chart has no area in the lightmap,
	/// so each luxel is lit from the middle of the line across the triangle where it lies.
	/// </summary>
	static void RasterizeThin( BakeVertex a, BakeVertex b, BakeVertex c, float luxelSize, Vector2Int size, float[] nearest, int[] slots, List<Luxel> luxels, List<Vector4> tangents, List<int> sources )
	{
		var (pa, na, ta, ua) = a;
		var (pb, nb, tb, ub) = b;
		var (pc, nc, tc, uc) = c;

		var y = (int)MathF.Floor( ua.y );
		if ( y < 0 || y >= size.y ) return;

		var min = MathF.Min( ua.x, MathF.Min( ub.x, uc.x ) );
		var max = MathF.Max( ua.x, MathF.Max( ub.x, uc.x ) );

		var cross = Vector3.Cross( pb - pa, pc - pa );
		var face = cross.Normal;
		if ( Vector3.Dot( face, na + nb + nc ) < 0 ) face = -face;

		// The way the row runs over the surface. A chart that is one point in the lightmap has none, so along an edge
		var along = (ub.x - ua.x) * Vector3.Cross( cross, pa - pc ) + (uc.x - ua.x) * Vector3.Cross( cross, pb - pa );
		var du = (max > min ? along.Normal : (pb - pa).Normal) * luxelSize;
		var dv = Vector3.Cross( face, du );

		var x0 = Math.Max( 0, (int)MathF.Floor( min - 0.5f ) );
		var x1 = Math.Min( size.x - 1, (int)MathF.Floor( max + 0.5f ) );

		for ( int x = x0; x <= x1; x++ )
		{
			var pixel = y * size.x + x;
			var centre = x + 0.5f;
			var u = Math.Clamp( centre, min, max );
			var distance = MathF.Abs( centre - u );

			// A bilinear tap along the row reaches a luxel less than one away. The row above and below are never tapped
			if ( distance >= 1 || distance >= nearest[pixel] ) continue;
			nearest[pixel] = distance;

			var source = -1;
			if ( distance > 0 )
			{
				var sx = (int)MathF.Floor( u + (u - centre) / distance * 0.75f );
				if ( sx >= 0 && sx < size.x ) source = y * size.x + sx;
			}

			var weights = Across( u, ua.x, ub.x, uc.x );

			var luxel = new Luxel
			{
				Position = pa * weights.x + pb * weights.y + pc * weights.z,
				Normal = (na * weights.x + nb * weights.y + nc * weights.z) is var normal && normal.LengthSquared > 1e-6f ? normal.Normal : face,
				Du = du,
				Dv = dv,
				Pixel = (uint)(x | y << 16),
				Thin = 1,
			};

			Store( pixel, luxel, ta * weights.x + tb * weights.y + tc * weights.z, source, slots, luxels, tangents, sources );
		}
	}

	/// <summary>
	/// Barycentric weights of the middle of the line across a triangle where its lightmap u is <paramref name="u"/>.
	/// All three equal is a chart one luxel across, so its centroid.
	/// </summary>
	internal static Vector3 Across( float u, float ua, float ub, float uc )
	{
		var sum = Vector3.Zero;
		var hits = 0;

		Edge( ua, ub, new Vector3( 1, 0, 0 ), new Vector3( 0, 1, 0 ) );
		Edge( ub, uc, new Vector3( 0, 1, 0 ), new Vector3( 0, 0, 1 ) );
		Edge( uc, ua, new Vector3( 0, 0, 1 ), new Vector3( 1, 0, 0 ) );

		return hits > 0 ? sum / hits : new Vector3( 1 / 3f );

		void Edge( float from, float to, Vector3 fromWeights, Vector3 toWeights )
		{
			if ( from == to || (u - from) * (u - to) > 0 ) return;

			var t = (u - from) / (to - from);
			sum += fromWeights * (1 - t) + toWeights * t;
			hits++;
		}
	}

	/// <summary>
	/// Barycentric weights of the point on a triangle nearest to a point, and how far away that is.
	/// </summary>
	static Vector3 ClosestWeights( Vector2 p, Vector2 a, Vector2 b, Vector2 c, float area, out float distance )
	{
		var v = ((p.x - a.x) * (c.y - a.y) - (c.x - a.x) * (p.y - a.y)) / area;
		var w = ((b.x - a.x) * (p.y - a.y) - (p.x - a.x) * (b.y - a.y)) / area;

		if ( v >= 0 && w >= 0 && v + w <= 1 )
		{
			distance = 0;
			return new Vector3( 1 - v - w, v, w );
		}

		distance = float.MaxValue;
		var weights = Vector3.Zero;
		Edge( p, a, b, new Vector3( 1, 0, 0 ), new Vector3( 0, 1, 0 ), ref distance, ref weights );
		Edge( p, b, c, new Vector3( 0, 1, 0 ), new Vector3( 0, 0, 1 ), ref distance, ref weights );
		Edge( p, c, a, new Vector3( 0, 0, 1 ), new Vector3( 1, 0, 0 ), ref distance, ref weights );
		return weights;

		static void Edge( Vector2 p, Vector2 from, Vector2 to, Vector3 fromWeights, Vector3 toWeights, ref float distance, ref Vector3 weights )
		{
			var along = to - from;
			var t = Math.Clamp( Vector2.Dot( p - from, along ) / along.LengthSquared, 0, 1 );
			var d = Vector2.Distance( p, from + along * t );
			if ( d >= distance ) return;

			distance = d;
			weights = fromWeights * (1 - t) + toWeights * t;
		}
	}
}
