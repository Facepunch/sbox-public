using Borealis.Source2.Materials;
using Borealis.Source2.Resources;
using NativeEngine;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Text;
using CompiledSound = Borealis.Source2.Sounds.SoundResource;

namespace ResourceTests;

/// <summary>
/// Borealis.Source2's C# readers of compiled resources against native's reading of the same bytes
/// (<c>ResourceReaderGlue</c>): the container's block table, every KV3 block's tree, materials as
/// <c>CMaterial2::CreateMaterialFromResource</c> takes them, texture headers and mips as <c>DecompressTextureBits</c> makes
/// them, and sounds as the sound system loads them. PRs compare fixed fixtures; Slow tests compare every compiled file
/// of each kind in the game folder, skipping LFS pointers (content not fetched).
/// </summary>
[TestClass]
public unsafe class CompiledResourceReaderTests
{
	// Stable, bounded PR fixtures. The Slow cases below still compare the entire installed corpus.
	static readonly Dictionary<string, string[]> Fixtures = new()
	{
		[".vmat_c"] = ["core/materials/default/white.vmat_c", "core/materials/error.vmat_c", "core/materials/dev/depth_only.vmat_c"],
		[".vmdl_c"] = ["core/models/dev/box.vmdl_c", "core/models/dev/plane.vmdl_c", "core/models/editor/scripted_sequence.vmdl_c"],
		[".vmesh_c"] = ["core/models/dev/error.vmesh_c", "core/models/editor/scripted_sequence_mesh.vmesh_c"],
		[".vphys_c"] = ["core/models/editor/scripted_sequence.vphys_c"],
		[".vtex_c"] = ["core/dev/env_cubemap_black.vtex_c", "core/materials/dev/color_test_image.vtex_c", "core/materials/dev/flat_normal.vtex_c", "core/materials/dev/primary_white_color.vtex_c"],
		[".vsnd_c"] = ["core/sounds/common/null.vsnd_c", "core/sounds/kenney/ui/click_002.vsnd_c"],
	};

	static IEnumerable<(string Path, byte[] Data)> Files( string extension, bool exhaustive )
	{
		var root = Environment.CurrentDirectory;
		IEnumerable<string> paths;
		if ( exhaustive )
		{
			paths = new FileSystemEnumerable<string>( root, ( ref FileSystemEntry entry ) => entry.ToFullPath(), new EnumerationOptions { RecurseSubdirectories = true } )
			{
				ShouldIncludePredicate = ( ref FileSystemEntry entry ) => !entry.IsDirectory && entry.FileName.EndsWith( extension, StringComparison.OrdinalIgnoreCase ),
				ShouldRecursePredicate = ( ref FileSystemEntry entry ) => !IsScratchFolder( entry.FileName.ToString() ),
			}.OrderBy( path => path, StringComparer.Ordinal );
		}
		else
		{
			paths = Fixtures[extension].Select( path => Path.Combine( root, path ) );
		}

		var count = 0;
		foreach ( var path in paths )
		{
			var relative = Path.GetRelativePath( root, path ).Replace( '\\', '/' );
			if ( relative.StartsWith( ".source2/" ) || relative.StartsWith( "download/" ) || relative.Contains( "/.source2/" ) ) continue;
			if ( !File.Exists( path ) ) Missing.Content( $"Missing compiled resource fixture: {relative}" );

			// Hold only the file being compared, not every texture/model/sound in the game.
			var data = File.ReadAllBytes( path );
			if ( data.AsSpan().StartsWith( "version https://git-lfs"u8 ) )
			{
				if ( !exhaustive ) Missing.Content( $"Compiled resource fixture is an LFS pointer: {relative}" );
				continue;
			}

			count++;
			yield return (relative, data);
		}

		if ( count == 0 ) Missing.Content( $"No {extension} files under {root}" );
	}

	/// <summary>A folder a test made for itself: its name ends in a GUID (<c>name_0123...cdef</c>, with or without dashes).</summary>
	static bool IsScratchFolder( string name ) =>
		name.Length >= 32 && Guid.TryParseExact( name.AsSpan( name.Length - 32 ), "N", out _ ) ||
		name.Length >= 36 && Guid.TryParseExact( name.AsSpan( name.Length - 36 ), "D", out _ );

	/// <summary>Every failure of every file, each file's first few; the test fails if there are any.</summary>
	sealed class Failures
	{
		readonly List<string> lines = new();
		int files;

		public int Checked;

		public void File( string path, List<string> problems )
		{
			Checked++;
			if ( problems.Count == 0 ) return;
			files++;
			if ( lines.Count < 200 ) lines.Add( $"{path}: {string.Join( "; ", problems.Take( 4 ) )}{(problems.Count > 4 ? $" (+{problems.Count - 4})" : "")}" );
		}

		public void Assert( string what )
		{
			Console.WriteLine( $"{what}: {Checked} files, {files} differ" );
			foreach ( var line in lines ) Console.WriteLine( line );
			Microsoft.VisualStudio.TestTools.UnitTesting.Assert.AreEqual( 0, files, $"{what}: {files} of {Checked} files differ from native\n{string.Join( "\n", lines.Take( 40 ) )}" );
		}
	}

	static string FourCC( uint type ) => Encoding.ASCII.GetString( BitConverter.GetBytes( type ) );

	/// <summary>The block table as native reads it, against <see cref="ResourceFile.Entries"/>.</summary>
	static void CompareContainer( byte[] data, ResourceFile resource, List<string> problems )
	{
		fixed ( byte* p = data )
		{
			var count = ResourceReaderGlue.BlockCount( (IntPtr)p, data.Length );
			if ( count != resource.Entries.Count )
			{
				problems.Add( $"{resource.Entries.Count} blocks, native {count}" );
				return;
			}

			for ( int i = 0; i < count; i++ )
			{
				var (type, offset, size) = resource.Entries[i];
				var nativeType = FourCC( ResourceReaderGlue.BlockType( (IntPtr)p, data.Length, i ) );
				var nativeOffset = ResourceReaderGlue.BlockOffset( (IntPtr)p, data.Length, i );
				var nativeSize = ResourceReaderGlue.BlockSize( (IntPtr)p, data.Length, i );

				// An empty block's data may be null natively
				if ( type != nativeType || size != nativeSize || (size > 0 && offset != nativeOffset) )
					problems.Add( $"block {i} {type} at {offset} of {size}, native {nativeType} at {nativeOffset} of {nativeSize}" );
			}
		}

		if ( resource.HeaderSize != (int)BinaryPrimitives.ReadUInt32LittleEndian( data ) ) problems.Add( "header size" );
		if ( resource.ResourceVersion != BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( 6 ) ) ) problems.Add( "resource version" );
	}

	/// <summary>Whether a block is binary KV3 (any version), as its magic says.</summary>
	static bool IsKv3( ReadOnlySpan<byte> block )
	{
		if ( block.Length < 4 ) return false;
		var magic = BinaryPrimitives.ReadUInt32LittleEndian( block );
		return (magic & 0xFFFFFF00) == 0x4B563300 || magic == 0x03564B56;
	}

	/// <summary>A KV3 block as native loads it; the caller deletes it.</summary>
	static KeyValues3 LoadNative( ReadOnlySpan<byte> block )
	{
		fixed ( byte* p = block ) return ResourceReaderGlue.LoadKV3( (IntPtr)p, block.Length );
	}

	/// <summary>A C# KV3 value against native's, recursively; differences by path.</summary>
	static void CompareKv3( object managed, KeyValues3 native, string path, List<string> problems )
	{
		if ( problems.Count > 20 ) return;
		var type = native.GetType_Native();
		switch ( type )
		{
			case KeyValues3Type_t.KEYVALUES3_TYPE_NULL:
				if ( managed is not null ) problems.Add( $"{path}: {managed}, native null" );
				return;

			case KeyValues3Type_t.KEYVALUES3_TYPE_BOOL:
				if ( managed is not bool b || b != native.GetValueBool() ) problems.Add( $"{path}: {Show( managed )}, native {native.GetValueBool()}" );
				return;

			case KeyValues3Type_t.KEYVALUES3_TYPE_INT64:
				{
					var value = native.GetValueInt64();
					if ( managed is not (int or long or uint) || Convert.ToInt64( managed ) != value ) problems.Add( $"{path}: {Show( managed )}, native int {value}" );
					return;
				}

			case KeyValues3Type_t.KEYVALUES3_TYPE_UINT64:
				{
					var value = native.GetValueUint64();
					if ( managed is not (uint or ulong or int or long) || Convert.ToUInt64( managed ) != value ) problems.Add( $"{path}: {Show( managed )}, native uint {value}" );
					return;
				}

			case KeyValues3Type_t.KEYVALUES3_TYPE_DOUBLE:
				{
					var value = native.GetValueDouble();
					var got = managed switch { float f => f, double d => d, _ => double.NaN };
					if ( !(got == value || (double.IsNaN( got ) && double.IsNaN( value ) && managed is float or double)) ) problems.Add( $"{path}: {Show( managed )}, native double {value:R}" );
					return;
				}

			case KeyValues3Type_t.KEYVALUES3_TYPE_STRING:
				{
					var value = native.GetValueString();
					if ( managed is not string s || s != value ) problems.Add( $"{path}: {Show( managed )}, native \"{value}\"" );
					return;
				}

			case KeyValues3Type_t.KEYVALUES3_TYPE_BINARY_BLOB:
				{
					var size = native.GetBinaryBlobSize();
					var bytes = new byte[size];
					fixed ( byte* p = bytes ) native.CopyBinaryBlob( (IntPtr)p, size );
					if ( managed is not byte[] blob || !blob.AsSpan().SequenceEqual( bytes ) ) problems.Add( $"{path}: {Show( managed )}, native blob of {size}" );
					return;
				}

			case KeyValues3Type_t.KEYVALUES3_TYPE_ARRAY:
				{
					var length = native.GetArrayLength();
					if ( managed is not object[] array || array.Length != length )
					{
						problems.Add( $"{path}: {Show( managed )}, native array of {length}" );
						return;
					}

					for ( int i = 0; i < length; i++ ) CompareKv3( array[i], native.GetArrayElement( i ), $"{path}[{i}]", problems );
					return;
				}

			case KeyValues3Type_t.KEYVALUES3_TYPE_TABLE:
				{
					var count = native.GetMemberCount();
					if ( managed is not Dictionary<string, object> table || table.Count != count )
					{
						problems.Add( $"{path}: {Show( managed )}, native table of {count}" );
						return;
					}

					// In order, as written
					int index = 0;
					foreach ( var (name, value) in table )
					{
						var nativeName = native.GetMemberName( index );
						if ( name != nativeName ) problems.Add( $"{path}: member {index} {name}, native {nativeName}" );
						CompareKv3( value, native.GetMember( index ), $"{path}.{name}", problems );
						index++;
					}

					return;
				}

			default:
				problems.Add( $"{path}: native type {type}" );
				return;
		}
	}

	static string Show( object value ) => value switch
	{
		null => "null",
		string s => $"\"{s}\"",
		object[] a => $"array of {a.Length}",
		Dictionary<string, object> t => $"table of {t.Count}",
		byte[] b => $"blob of {b.Length}",
		_ => $"{value.GetType().Name} {value}",
	};

	/// <summary>The block table and every KV3 block of each file of a kind against native.</summary>
	static void ContainersAndKv3( string extension, bool exhaustive = false )
	{
		var failures = new Failures();
		int blocks = 0;
		foreach ( var (path, data) in Files( extension, exhaustive ) )
		{
			var problems = new List<string>();
			try
			{
				var resource = ResourceFile.Read( data );
				CompareContainer( data, resource, problems );

				foreach ( var (type, offset, size) in resource.Entries )
				{
					var block = data.AsSpan( offset, size );
					if ( !IsKv3( block ) ) continue;
					blocks++;

					var native = LoadNative( block );
					if ( native.IsNull )
					{
						problems.Add( $"{type}: native doesn't load it" );
						continue;
					}

					try
					{
						CompareKv3( Kv3.Read( block ), native, type, problems );
					}
					catch ( InvalidDataException e )
					{
						problems.Add( $"{type}: {e.Message}" );
					}
					finally
					{
						native.DeleteThis();
					}
				}
			}
			catch ( InvalidDataException e )
			{
				problems.Add( e.Message );
			}

			failures.File( path, problems );
		}

		Console.WriteLine( $"{blocks} KV3 blocks" );
		failures.Assert( extension );
	}

	[TestMethod, TestCategory( "Slow" )]
	[DataRow( ".vmat_c" )]
	[DataRow( ".vmdl_c" )]
	[DataRow( ".vmesh_c" )]
	[DataRow( ".vphys_c" )]
	[DataRow( ".vtex_c" )]
	[DataRow( ".vsnd_c" )]
	public void AllContainersMatchNative( string extension ) => ContainersAndKv3( extension, true );

	[TestMethod]
	public void MaterialContainersMatchNative() => ContainersAndKv3( ".vmat_c" );

	[TestMethod]
	public void ModelContainersMatchNative() => ContainersAndKv3( ".vmdl_c" );

	[TestMethod]
	public void MeshContainersMatchNative() => ContainersAndKv3( ".vmesh_c" );

	[TestMethod]
	public void PhysicsContainersMatchNative() => ContainersAndKv3( ".vphys_c" );

	[TestMethod]
	public void TextureContainersMatchNative() => ContainersAndKv3( ".vtex_c" );

	[TestMethod]
	public void SoundContainersMatchNative() => ContainersAndKv3( ".vsnd_c" );

	/// <summary>
	/// Each material's parameters and attributes as native takes them from <c>MaterialResourceData_t</c> (after the
	/// managed upgraders native runs on load, which turn bark into foliage), against <see cref="MaterialFile"/>: each
	/// parameter as <c>FindParamByName</c> finds it (the first of its name), each attribute as the last one set.
	/// </summary>
	[TestMethod]
	public void MaterialsMatchNative() => CompareMaterials( false );

	[TestMethod, TestCategory( "Slow" )]
	public void AllMaterialsMatchNative() => CompareMaterials( true );

	static void CompareMaterials( bool exhaustive )
	{
		var failures = new Failures();
		foreach ( var (path, data) in Files( ".vmat_c", exhaustive ) )
		{
			var problems = new List<string>();
			try
			{
				var material = MaterialFile.Read( data );
				var block = ResourceFile.Read( data ).Block( "DATA" );
				var native = LoadNative( block );
				if ( native.IsNull )
				{
					failures.File( path, ["native doesn't load it"] );
					continue;
				}

				try
				{
					// An upgraded material's parameters may change kind (bark's animation feature becomes a float); native
					// loads every parameter as four floats by name, so only its values by name are compared
					var shader = native.GetMemberString( "m_shaderName" );
					Sandbox.Internal.CompiledAssetUpgrader.UpgradeCompiled( path, native );
					var upgraded = native.GetMemberString( "m_shaderName" ) != shader;
					CompareMaterial( material, native, upgraded, problems );
				}
				finally
				{
					native.DeleteThis();
				}
			}
			catch ( InvalidDataException e )
			{
				problems.Add( e.Message );
			}

			failures.File( path, problems );
		}

		failures.Assert( "materials" );
	}

	/// <summary>A material list's (name, value) pairs as native has them, in order.</summary>
	static List<(string Name, KeyValues3 Value)> NativeList( KeyValues3 root, string list, string valueKey )
	{
		var result = new List<(string, KeyValues3)>();
		var array = root.FindMember( list );
		if ( array.IsNull || !array.IsArray() ) return result;
		for ( int i = 0; i < array.GetArrayLength(); i++ )
		{
			var entry = array.GetArrayElement( i );
			result.Add( (entry.GetMemberString( "m_name" ), entry.FindMember( valueKey )) );
		}

		return result;
	}

	static readonly Dictionary<string, string> GrimeTextures = new( StringComparer.OrdinalIgnoreCase )
	{
		["g_tGrimeColor"] = "g_tColor",
		["g_tGrimeNormal"] = "g_tNormal",
		["g_tGrimeRma"] = "g_tRma",
	};

	/// <summary>A KV3 number as native's schema transfer stores it into an <c>int32</c> or <c>float32</c>.</summary>
	static double NativeNumber( KeyValues3 value )
	{
		if ( value.IsNull ) return 0;
		return value.GetType_Native() switch
		{
			KeyValues3Type_t.KEYVALUES3_TYPE_BOOL => value.GetValueBool() ? 1 : 0,
			KeyValues3Type_t.KEYVALUES3_TYPE_INT64 => value.GetValueInt64(),
			KeyValues3Type_t.KEYVALUES3_TYPE_UINT64 => value.GetValueUint64(),
			KeyValues3Type_t.KEYVALUES3_TYPE_DOUBLE => value.GetValueDouble(),
			_ => 0,
		};
	}

	static float[] NativeVector( KeyValues3 value )
	{
		var result = new float[4];
		if ( value.IsNull || !value.IsArray() ) return result;
		for ( int i = 0; i < Math.Min( value.GetArrayLength(), 4 ); i++ ) result[i] = (float)NativeNumber( value.GetArrayElement( i ) );
		return result;
	}

	static string NativeString( KeyValues3 value ) => value.IsNull || value.GetType_Native() != KeyValues3Type_t.KEYVALUES3_TYPE_STRING ? null : value.GetValueString();

	static void CompareMaterial( MaterialFile material, KeyValues3 native, bool upgraded, List<string> problems )
	{
		var name = native.GetMemberString( "m_materialName" );
		var shader = native.GetMemberString( "m_shaderName" );
		if ( material.Name != name ) problems.Add( $"name {material.Name}, native {name}" );
		if ( material.Shader != shader ) problems.Add( $"shader {material.Shader}, native {shader}" );
		var version = (int)NativeNumber( native.FindMember( "m_shaderVersion" ) );
		if ( material.ShaderVersion != version ) problems.Add( $"shader version {material.ShaderVersion}, native {version}" );

		// Parameters: the first of a name
		void Params<T>( string list, string valueKey, IReadOnlyDictionary<string, T> managed, Func<KeyValues3, T> value, Func<T, T, bool> equal, Func<string, string> rename = null )
		{
			var expected = new Dictionary<string, T>( StringComparer.OrdinalIgnoreCase );
			foreach ( var (paramName, paramValue) in NativeList( native, list, valueKey ) )
				expected.TryAdd( rename?.Invoke( paramName ) ?? paramName, value( paramValue ) );
			Compare( list, expected, managed, equal );
		}

		// Attributes: each set over the last
		void Attributes<T>( string list, string valueKey, IReadOnlyDictionary<string, T> managed, Func<KeyValues3, T> value, Func<T, T, bool> equal )
		{
			var expected = new Dictionary<string, T>( StringComparer.OrdinalIgnoreCase );
			foreach ( var (attributeName, attributeValue) in NativeList( native, list, valueKey ) ) expected[attributeName] = value( attributeValue );
			Compare( list, expected, managed, equal );
		}

		void Compare<T>( string list, Dictionary<string, T> expected, IReadOnlyDictionary<string, T> managed, Func<T, T, bool> equal )
		{
			if ( expected.Count != managed.Count ) problems.Add( $"{list}: {managed.Count}, native {expected.Count}" );
			foreach ( var (key, value) in expected )
			{
				if ( !managed.TryGetValue( key, out var got ) ) problems.Add( $"{list}: no {key}" );
				else if ( !equal( got, value ) ) problems.Add( $"{list}: {key} {Format( got )}, native {Format( value )}" );
			}
		}

		static string Format( object value ) => value is float[] v ? $"[{string.Join( ", ", v )}]" : $"{value}";
		static bool Same( float[] a, float[] b ) => a.AsSpan().SequenceEqual( b );

		if ( !upgraded )
		{
			Params( "m_intParams", "m_nValue", material.Ints, v => (int)NativeNumber( v ), ( a, b ) => a == b );
			Params( "m_floatParams", "m_flValue", material.Floats, v => (float)NativeNumber( v ), ( a, b ) => a.Equals( b ) );
			Params( "m_vectorParams", "m_value", material.Vectors, NativeVector, Same );
		}

		Params( "m_textureParams", "m_pValue", material.Textures, NativeString, ( a, b ) => a == b, n => GrimeTextures.GetValueOrDefault( n, n ) );
		Attributes( "m_intAttributes", "m_nValue", material.IntAttributes, v => (int)NativeNumber( v ), ( a, b ) => a == b );
		Attributes( "m_floatAttributes", "m_flValue", material.FloatAttributes, v => (float)NativeNumber( v ), ( a, b ) => a.Equals( b ) );
		Attributes( "m_vectorAttributes", "m_value", material.VectorAttributes, NativeVector, Same );
		Attributes( "m_textureAttributes", "m_pValue", material.TextureAttributes, NativeString, ( a, b ) => a == b );
		Attributes( "m_stringAttributes", "m_value", material.StringAttributes, NativeString, ( a, b ) => a == b );

		var used = native.FindMember( "m_renderAttributesUsed" );
		var expectedUsed = new List<string>();
		if ( !used.IsNull && used.IsArray() )
			for ( int i = 0; i < used.GetArrayLength(); i++ ) expectedUsed.Add( NativeString( used.GetArrayElement( i ) ) );
		if ( !expectedUsed.SequenceEqual( material.RenderAttributesUsed ) ) problems.Add( $"render attributes used [{string.Join( ", ", material.RenderAttributesUsed )}], native [{string.Join( ", ", expectedUsed )}]" );

		// What Borealis binds: each parameter by name as FindParamByName finds it, ints, floats, vectors in turn
		foreach ( var (paramName, _) in NativeList( native, "m_floatParams", "m_flValue" ).Concat( NativeList( native, "m_vectorParams", "m_value" ) ).Concat( NativeList( native, "m_intParams", "m_nValue" ) ) )
		{
			var first = NativeList( native, "m_intParams", "m_nValue" ).Select( x => (x.Name, Value: (float[])[(float)(int)NativeNumber( x.Value )]) )
				.Concat( NativeList( native, "m_floatParams", "m_flValue" ).Select( x => (x.Name, Value: (float[])[(float)NativeNumber( x.Value )]) ) )
				.Concat( NativeList( native, "m_vectorParams", "m_value" ).Select( x => (x.Name, Value: NativeVector( x.Value )) ) )
				.First( x => string.Equals( x.Name, paramName, StringComparison.OrdinalIgnoreCase ) ).Value;
			var got = material.Value( paramName );
			if ( got is null || !got.AsSpan().SequenceEqual( first ) ) problems.Add( $"value {paramName} {(got is null ? "none" : Format( got ))}, native {Format( first )}" );
		}
	}

	/// <summary>
	/// Each texture's header as native reads it, and its mips decoded as <c>DecompressTextureBits</c> decodes them (every
	/// mip, smallest first), against <see cref="TextureFile"/> and <see cref="TextureHeader"/>. PNG textures and formats
	/// Borealis.Vulkan has no form of are compared by header only.
	/// </summary>
	[TestMethod]
	public void TexturesMatchNative() => CompareTextures( false );

	[TestMethod, TestCategory( "Slow" )]
	public void AllTexturesMatchNative() => CompareTextures( true );

	static void CompareTextures( bool exhaustive )
	{
		const int VolumeFlag = 0x20;
		var failures = new Failures();
		int decoded = 0;
		foreach ( var (path, data) in Files( ".vtex_c", exhaustive ) )
		{
			var problems = new List<string>();
			try
			{
				var texture = TextureFile.Read( data );
				var header = TextureHeader.Read( data );
				int Field( int field )
				{
					fixed ( byte* p = data ) return ResourceReaderGlue.TextureField( (IntPtr)p, data.Length, field );
				}

				void Same( string what, long managed, long native )
				{
					if ( managed != native ) problems.Add( $"{what} {managed}, native {native}" );
				}

				var width = Field( 0 );
				var height = Field( 1 );
				var depth = Field( 2 );
				var format = Field( 3 );
				var mips = Field( 4 );
				var flags = Field( 5 );
				var slices = Field( 7 );
				var volumeDepth = Field( 8 );

				Same( "header width", header.Width, width );
				Same( "header height", header.Height, height );
				Same( "header depth", header.Depth, depth );
				Same( "header format", header.Format, format );
				Same( "header mips", header.Mips, mips );
				Same( "header flags", header.Flags, flags );
				Same( "display width", header.DisplayWidth, Field( 11 ) );
				Same( "display height", header.DisplayHeight, Field( 12 ) );
				Same( "motion vectors", header.MotionVectorsMaxDistance, Field( 13 ) );
				Same( "has sheet", header.Sheet is null ? 0 : 1, Field( 15 ) >= 0 ? 1 : 0 );

				Same( "width", texture.Width, width );
				Same( "height", texture.Height, height );
				Same( "depth", texture.Depth, (flags & VolumeFlag) != 0 ? Math.Max( volumeDepth, 1 ) : 1 );
				Same( "slices", texture.Slices, slices );
				Same( "format", texture.SourceFormat, format );

				// A PNG's mips are made from it; the rest are as stored
				var png = format is 16 or 18;
				if ( !png ) Same( "mips", texture.Mips, Math.Max( mips, 1 ) );

				if ( !png && texture.Format != Borealis.Vulkan.Format.Unknown )
				{
					fixed ( byte* p = data )
					{
						var size = ResourceReaderGlue.DecompressTexture( (IntPtr)p, data.Length, IntPtr.Zero, 0 );
						var bytes = new byte[Math.Max( size, 0 )];
						fixed ( byte* d = bytes ) ResourceReaderGlue.DecompressTexture( (IntPtr)p, data.Length, (IntPtr)d, bytes.Length );

						var at = 0;
						for ( int mip = texture.Mips - 1; mip >= 0; mip-- )
						{
							var managed = texture.Mip( mip );
							if ( at + managed.Length > bytes.Length )
							{
								problems.Add( $"mip {mip} of {managed.Length} bytes at {at} runs past native's {bytes.Length}" );
								break;
							}

							if ( !managed.SequenceEqual( bytes.AsSpan( at, managed.Length ) ) ) problems.Add( $"mip {mip} differs" );
							at += managed.Length;
						}

						if ( at != bytes.Length ) problems.Add( $"mips {at} bytes, native {bytes.Length}" );
						decoded++;
					}
				}
			}
			catch ( Exception e ) when ( e is InvalidDataException or NotSupportedException )
			{
				problems.Add( e.Message );
			}

			failures.File( path, problems );
		}

		Console.WriteLine( $"{decoded} textures' mips compared" );
		failures.Assert( "textures" );
	}

	/// <summary>Each sound as the sound system loads it (old versions brought up to date), against the C# reader.</summary>
	[TestMethod]
	public void SoundsMatchNative() => CompareSounds( false );

	[TestMethod, TestCategory( "Slow" )]
	public void AllSoundsMatchNative() => CompareSounds( true );

	static void CompareSounds( bool exhaustive )
	{
		var failures = new Failures();
		var formats = new Dictionary<string, int>();
		foreach ( var (path, data) in Files( ".vsnd_c", exhaustive ) )
		{
			var problems = new List<string>();
			try
			{
				var sound = CompiledSound.Read( data );
				int Field( int field )
				{
					fixed ( byte* p = data ) return ResourceReaderGlue.SoundField( (IntPtr)p, data.Length, field );
				}

				byte[] NativeArray( int which )
				{
					fixed ( byte* p = data )
					{
						var size = ResourceReaderGlue.SoundArray( (IntPtr)p, data.Length, which, IntPtr.Zero, 0 );
						var bytes = new byte[Math.Max( size, 0 )];
						fixed ( byte* d = bytes ) ResourceReaderGlue.SoundArray( (IntPtr)p, data.Length, which, (IntPtr)d, bytes.Length );
						return bytes;
					}
				}

				void Same( string what, long managed, long native )
				{
					if ( managed != native ) problems.Add( $"{what} {managed}, native {native}" );
				}

				Same( "rate", sound.Rate, Field( 0 ) );
				Same( "format", (int)sound.Format, Field( 1 ) );
				Same( "channels", sound.Channels, Field( 2 ) );
				Same( "loop start", sound.LoopStart, Field( 3 ) );
				Same( "loop end", sound.LoopEnd, Field( 4 ) );
				Same( "samples", sound.SampleCount, Field( 5 ) );
				Same( "duration", BitConverter.SingleToInt32Bits( sound.Duration ), Field( 6 ) );
				Same( "samples size", sound.SamplesSize, Field( 7 ) );
				Same( "samples offset", sound.SamplesOffset, Field( 8 ) );
				Same( "wave header", sound.WaveHeader.Length, Field( 9 ) );
				Same( "seek table", sound.SeekTable.Length, Field( 10 ) );
				Same( "frame size", sound.SampleFrameSize, Field( 11 ) );
				Same( "bits", sound.BitsPerSample, Field( 12 ) );
				Same( "version", sound.Version, Field( 13 ) );

				if ( !sound.WaveHeader.AsSpan().SequenceEqual( NativeArray( 0 ) ) ) problems.Add( "wave header differs" );
				var seek = NativeArray( 1 );
				for ( int i = 0; i < Math.Min( sound.SeekTable.Length, seek.Length / 4 ); i++ )
				{
					if ( sound.SeekTable[i] != BinaryPrimitives.ReadUInt32LittleEndian( seek.AsSpan( i * 4 ) ) )
					{
						problems.Add( $"seek entry {i} differs" );
						break;
					}
				}

				// The samples are where native streams them from
				var offset = Field( 8 );
				var size = Field( 7 );
				if ( offset < 0 || (long)offset + size > data.Length || !sound.Samples.Span.SequenceEqual( data.AsSpan( offset, size ) ) ) problems.Add( "samples differ" );

				var key = $"v{sound.Version} {sound.Format}";
				formats[key] = formats.GetValueOrDefault( key ) + 1;
			}
			catch ( InvalidDataException e )
			{
				problems.Add( e.Message );
			}

			failures.File( path, problems );
		}

		Console.WriteLine( string.Join( ", ", formats.OrderBy( x => x.Key ).Select( x => $"{x.Key}: {x.Value}" ) ) );
		failures.Assert( "sounds" );
	}
}
