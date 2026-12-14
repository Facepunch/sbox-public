using Borealis.Source2.Materials;
using Borealis.Source2.World;
using Borealis.Vulkan;

namespace Sandbox.Mounting.Source2;

sealed partial class WorldScene
{
	// Like the generated models, these textures must survive the scene file round trip.
	readonly Dictionary<string, Texture> lightingTextures = new();
	bool shadowMask;

	void LoadLighting( Scene scene, WorldFile world )
	{
		string Find( string name ) => world.Lightmaps.FirstOrDefault( path => System.IO.Path.GetFileNameWithoutExtension( path ) == name );
		Texture Load( string file ) => local.FindDependency( file, ResourceType.Texture ) is { } path ? Texture.Load( path, false ) : null;

		// The mount's shaders decode either directional or spherical harmonic lightmaps.
		var irradiance = Find( "irradiance" );
		var direction = Find( "directional_irradiance" );
		if ( irradiance is null || direction is null )
		{
			irradiance = Find( "directional_irradiance_sh2_dc" );
			direction = Find( "directional_irradiance_sh2_lum" );
		}
		if ( irradiance is null || direction is null ) return;

		Texture indices, strengths;
		if ( Find( "direct_light_shadows" ) is { } mask )
		{
			indices = ShadowTexture( "surface_indices.vtex" );
			strengths = ShadowTexture( mask );
			shadowMask = true;
		}
		else
		{
			indices = Load( Find( "direct_light_indices" ) );
			strengths = Load( Find( "direct_light_strengths" ) );
		}

		if ( indices is not { IsError: false } || strengths is not { IsError: false } ) return;
		if ( Load( irradiance ) is not { IsError: false } indirect || Load( direction ) is not { IsError: false } directional ) return;

		scene.LightingMode = SceneLightingMode.Lightmap;
		scene.Lightmap.Textures = new LightmapTextures( indices, strengths, indirect, directional )
		{
			UvScale = new Vector2( world.LightmapUvScale.X, world.LightmapUvScale.Y )
		};
	}

	Texture ShadowTexture( string source )
	{
		if ( lightingTextures.TryGetValue( source, out var existing ) ) return existing;
		var name = $"{ResourcePrefix}/lighting/{source}";
		return lightingTextures[source] = source switch
		{
			"surface_indices.vtex" => Texture.CreateArray( 1, 1, 1 ).WithName( name ).WithData( [0, 255, 255, 255] ).Finish(),
			"probe_indices.vtex" => Texture.CreateVolume( 1, 1, 1 ).WithName( name ).WithData( [0, 255, 255, 255] ).Finish(),
			_ => ConvertMask( source, name )
		};
	}

	// Channel masks store occlusion. A scene bake stores the square root of the amount
	// of light reaching each texel, and a second texture assigning channels to lights.
	Texture ConvertMask( string source, string name )
	{
		if ( local.ReadDependency( source ) is not { } bytes ) return null;
		var mask = TextureFile.Read( bytes );
		var format = mask.Format switch
		{
			Format.BC4Unorm => ImageFormat.ATI1N,
			Format.BC5Unorm => ImageFormat.ATI2N,
			Format.BC7Unorm => ImageFormat.BC7,
			_ => (ImageFormat?)null
		};
		if ( format is null || mask.Width % 4 != 0 || mask.Height % 4 != 0 ) return null;

		// The sun uses channel zero. Other lights are rendered in realtime. Decode
		// in strips to avoid a GPU readback and a full RGBA copy of an 8K atlas.
		int count = checked(mask.Width * mask.Height * mask.Depth);
		var strengths = new byte[count];
		var blocks = mask.MipData[0].AsSpan();
		int strip = mask.Width * Math.Min( mask.Height, 256 );
		var pixels = new byte[strip * 4];
		Span<byte> visibility = stackalloc byte[256];
		for ( int i = 0; i < visibility.Length; i++ )
			visibility[i] = (byte)MathF.Round( 255 * MathF.Sqrt( 1 - i / 255f ) );

		for ( int start = 0; start < count; start += strip )
		{
			int length = Math.Min( strip, count - start );
			int offset = format == ImageFormat.ATI1N ? start / 2 : start;
			Texture.ConvertImageDataTo( blocks[offset..], format.Value, pixels, ImageFormat.BGRA8888, mask.Width, length / mask.Width );
			for ( int i = 0; i < length; i++ ) strengths[start + i] = visibility[pixels[i * 4 + 2]];
		}

		return mask.Depth > 1
			? Texture.CreateVolume( mask.Width, mask.Height, mask.Depth, ImageFormat.I8 ).WithName( name ).WithData( strengths ).Finish()
			: Texture.CreateArray( mask.Width, mask.Height, 1, ImageFormat.I8 ).WithName( name ).WithData( strengths ).Finish();
	}

	// Keep decoded arrays only while reading the entity lump. Each environment probe
	// uses a single cubemap, with six faces in each mip.
	sealed class ProbeLighting( WorldScene scene )
	{
		static readonly uint CubemapTexture = MapEntity.Hash( "cubemaptexture" );
		static readonly uint ShadowMask = MapEntity.Hash( "lightprobetexture_dlshd" );
		readonly Dictionary<string, (TextureFile Array, byte[] Buffer)> cubemaps = new();

		public void Resolve( MapEntity entity, Dictionary<uint, string> values )
		{
			if ( !values.ContainsKey( CubemapTexture ) && !values.ContainsKey( ShadowMask ) ) return;
			if ( entity.Bool( "startdisabled" ) ) return;

			int index = entity.Int( "array_index", -1 );
			if ( index >= 0 && entity["cubemaptexture"] is string cube )
			{
				cube = cube.Replace( '\\', '/' );
				var key = $"cubemaps/{index}/{cube}";
				if ( !scene.lightingTextures.ContainsKey( key ) )
					scene.lightingTextures[key] = LoadCubemap( cube, index, $"{scene.ResourcePrefix}/lighting/{key}" );
				values[CubemapTexture] = scene.lightingTextures[key]?.ResourcePath;
			}
			if ( scene.shadowMask && entity["lightprobetexture_dlshd"] is string mask )
			{
				values[MapEntity.Hash( "lightprobetexture_dli" )] = scene.ShadowTexture( "probe_indices.vtex" ).ResourcePath;
				values[MapEntity.Hash( "lightprobetexture_dls" )] = scene.ShadowTexture( mask.Replace( '\\', '/' ) )?.ResourcePath;
			}
		}

		Texture LoadCubemap( string source, int index, string name )
		{
			var (array, pixels) = cubemaps.GetValueOrDefault( source );
			if ( array is null )
			{
				if ( scene.local.ReadDependency( source ) is not { } bytes ) return null;
				array = TextureFile.Read( bytes );
				if ( array.Dimension != TextureDimension.TextureCubeArray ) return null;
				// The texture builder copies the supplied data, so all probes can share one staging buffer.
				pixels = GC.AllocateUninitializedArray<byte>( checked((int)(array.HeldBytes / (array.Slices / 6))) );
				cubemaps.Add( source, (array, pixels) );
			}

			int count = array.Slices / 6;
			if ( (uint)index >= count || BorealisVulkanRenderBackend.ImageFormatOf( array.Format ) is not { } format ) return null;
			int offset = 0;
			for ( int mip = array.Mips - 1; mip >= 0; --mip )
			{
				var data = array.Mip( mip );
				int size = data.Length / count;
				data.Slice( index * size, size ).CopyTo( pixels.AsSpan( offset ) );
				offset += size;
			}

			return Texture.CreateCube( array.Width, array.Height, format )
				.WithName( name ).WithMips( array.Mips ).WithStaticUsage().WithData( pixels ).Finish();
		}
	}
}
