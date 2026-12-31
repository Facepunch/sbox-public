using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>Makes a <see cref="SourceScene"/> of a MagicaVoxel file: a cube for each voxel, without the sides others cover.</summary>
static class VoxReader
{
	const float Size = 4;

	static readonly Vector3[] cube = [new( 0, 0, 1 ), new( 0, 1, 1 ), new( 1, 1, 1 ), new( 1, 0, 1 ), new( 0, 0, 0 ), new( 0, 1, 0 ), new( 1, 1, 0 ), new( 1, 0, 0 )];

	static readonly (Vector3 Normal, int[] Corners)[] sides =
	[
		(new( 0, 0, 1 ), [0, 1, 2, 3]),
		(new( 0, 0, -1 ), [7, 6, 5, 4]),
		(new( -1, 0, 0 ), [0, 4, 5, 1]),
		(new( 0, 1, 0 ), [1, 5, 6, 2]),
		(new( 1, 0, 0 ), [2, 6, 7, 3]),
		(new( 0, -1, 0 ), [3, 7, 4, 0]),
	];

	public static SourceScene Read( ReadOnlySpan<byte> data )
	{
		if ( data.Length < 20 || !data.StartsWith( "VOX "u8 ) || !data[8..].StartsWith( "MAIN"u8 ) ) throw new InvalidDataException( "It isn't a MagicaVoxel file" );
		if ( Int( data[4..] ) is var version and not (150 or 200) ) throw new InvalidDataException( $"It's of version {version} of the format, which can't be read" );

		var (x, y, z) = (0, 0, 0);
		var voxels = default( ReadOnlySpan<byte> );
		var palette = DefaultPalette();
		var rest = data[20..];
		while ( rest.Length >= 12 )
		{
			var length = Int( rest[4..] );
			if ( length < 0 || length > rest.Length - 12 ) throw new InvalidDataException( "It's cut short" );

			var chunk = rest.Slice( 12, length );
			if ( rest.StartsWith( "SIZE"u8 ) && length >= 12 ) (x, y, z) = (Int( chunk ), Int( chunk[4..] ), Int( chunk[8..] ));
			else if ( rest.StartsWith( "XYZI"u8 ) && length >= 4 )
			{
				var count = Int( chunk );
				if ( count < 0 || count > (length - 4) / 4 ) throw new InvalidDataException( "It has fewer voxels than it says" );
				voxels = chunk.Slice( 4, count * 4 );
			}
			else if ( rest.StartsWith( "RGBA"u8 ) )
			{
				// The first is colour 1, and the last goes around to 0
				for ( var i = 0; i < Math.Min( length / 4, 256 ); i++ ) palette[(i + 1) % 256] = BinaryPrimitives.ReadUInt32LittleEndian( chunk[(i * 4)..] );
			}
			rest = rest[(12 + length)..];
		}
		if ( voxels.Length == 0 ) throw new InvalidDataException( "It has no voxels" );
		return Build( voxels, x, y, z, palette );
	}

	static int Int( ReadOnlySpan<byte> data ) => BinaryPrimitives.ReadInt32LittleEndian( data );

	static SourceScene Build( ReadOnlySpan<byte> voxels, int sizeX, int sizeY, int sizeZ, uint[] palette )
	{
		var filled = new HashSet<(int, int, int)>();
		for ( var i = 0; i < voxels.Length; i += 4 ) filled.Add( (voxels[i], voxels[i + 1], voxels[i + 2]) );

		var positions = new List<Vector3>();
		var normals = new List<float>();
		var coordinates = new List<float>();
		var colors = new List<float>();
		for ( var i = 0; i < voxels.Length; i += 4 )
		{
			var (x, y, z) = (voxels[i], voxels[i + 1], voxels[i + 2]);
			var color = palette[voxels[i + 3]];
			foreach ( var (normal, corners) in sides )
			{
				var beside = (X: x + (int)normal.x, Y: y + (int)normal.y, Z: z + (int)normal.z);
				if ( beside.X < sizeX && beside.Y < sizeY && beside.Z < sizeZ && filled.Contains( beside ) ) continue;

				foreach ( var corner in corners )
				{
					positions.Add( (new Vector3( x, y, z ) + cube[corner]) * Size );
					normals.AddRange( normal.x, normal.y, normal.z );
					colors.AddRange( (color & 255) / 255f, (color >> 8 & 255) / 255f, (color >> 16 & 255) / 255f, (color >> 24) / 255f );
				}
				coordinates.AddRange( 0, 1, 1, 1, 1, 0, 0, 0 );
			}
		}

		// Faces are the other way around from how their corners are listed
		var order = new int[positions.Count];
		for ( var i = 0; i < order.Length; i++ ) order[i] = i / 4 * 4 + 3 - i % 4;

		var scene = new SourceScene();
		scene.Nodes.Add( new() { Name = "default" } );
		var mesh = new SourceMesh { Name = "default", Node = 0, Positions = [.. positions], Corners = order, FaceSizes = [.. Enumerable.Repeat( 4, order.Length / 4 )], FaceMaterials = new int[order.Length / 4] };
		mesh.Materials.Add( new() { Name = "default", Path = "materials/default/vertex_color.vmat" } );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Name = "normal$0", Values = [.. normals], Corners = order } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Name = "texcoord$0", Values = [.. coordinates], Corners = order } );
		mesh.Streams.Add( new( "color", 0, 4 ) { Name = "color$0", Type = SourceStreamType.Color, Values = [.. colors], Corners = order } );
		scene.Meshes.Add( mesh );
		return scene;
	}

	/// <summary>Six levels each of blue, green and red, then ramps of red, green, blue and grey for what those leave out.</summary>
	static uint[] DefaultPalette()
	{
		var palette = new List<uint> { 0 };
		for ( var i = 0; i < 215; i++ )
		{
			static uint Level( int step ) => (uint)(255 - step % 6 * 51);
			palette.Add( 0xFF000000 | Level( i ) << 16 | Level( i / 6 ) << 8 | Level( i / 36 ) );
		}
		uint[] ramp = [0xEE, 0xDD, 0xBB, 0xAA, 0x88, 0x77, 0x55, 0x44, 0x22, 0x11];
		foreach ( var channels in (uint[])[0x000001, 0x000100, 0x010000, 0x010101] ) palette.AddRange( ramp.Select( x => 0xFF000000 | x * channels ) );
		return [.. palette];
	}
}
