using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Shader cache entries come from files anyone can make: a payload whose counts or lengths run past what it inflates to, or
/// that inflates past its budget, reads as a miss (the shader compiles again) without allocating what it claims, and a
/// valid entry still loads.
/// </summary>
[TestClass]
public class ShaderBinaryBoundsTests
{
	static byte[] Entry( Action<BinaryWriter> payload ) => ShaderCacheFile.Write( "key", [], payload );

	static bool ReadStage( ReadOnlyMemory<byte> entry, out CompiledPassStage stage )
		=> ShaderCacheFile.TryRead( entry, "key", x => x, ( r, dependencies ) => ShaderBinary.ReadPassStage( r, dependencies, false ), out stage );

	static bool ReadShader( byte[] entry, out CompiledShader shader )
		=> ShaderCacheFile.TryRead( entry, "key", x => x, ( r, dependencies ) => ShaderBinary.ReadShader( r, "m.shader", dependencies, false ), out shader );

	static CompiledStage Stage() => new()
	{
		Stage = StageKind.Pixel,
		Entry = "main",
		Spirv = [.. Enumerable.Range( 0, 4096 ).Select( i => (byte)i )],
		Bindings = [new ShaderBinding( "g_tColor", 1, 2, BindingKind.Texture, 1, TextureShape.Texture2D, null ) { Size = 0 }],
		Globals = null,
		Inputs = [],
		Specializations = [],
	};

	/// <summary>Bytes allocated on this thread while <paramref name="read"/> runs, and what it returned.</summary>
	static (long Bytes, bool Read) Measure( Func<bool> read )
	{
		read();
		var before = GC.GetAllocatedBytesForCurrentThread();
		var result = read();
		return (GC.GetAllocatedBytesForCurrentThread() - before, result);
	}

	[TestMethod]
	public void ValidEntriesLoad()
	{
		var entry = Entry( w => ShaderBinary.WritePassStage( w, new CompiledPassStage { Stage = Stage(), ThreadGroupSize = (8, 8, 1) } ) );
		Assert.IsTrue( ReadStage( entry, out var stage ) );
		CollectionAssert.AreEqual( Stage().Spirv, stage.Stage.Spirv );
		Assert.AreEqual( "g_tColor", stage.Stage.Bindings.Single().Variable );
		Assert.AreEqual( (8, 8, 1), stage.ThreadGroupSize );

		var shader = new CompiledShader { Name = "m", Tier = ShaderTier.Surface, Material = MaterialLayout.Create( "m", [] ), Passes = new Dictionary<string, CompiledPass> { ["Forward"] = new() { Name = "Forward", Pixel = Stage() } }, Generated = "", Hooks = SurfaceHooks.Light };
		Assert.IsTrue( ReadShader( Entry( w => ShaderBinary.WriteShader( w, shader ) ), out var read ) );
		CollectionAssert.AreEqual( Stage().Spirv, read.Passes["Forward"].Pixel.Spirv );
	}

	[TestMethod]
	public void TruncatedEntriesMiss()
	{
		var entry = Entry( w => ShaderBinary.WritePassStage( w, new CompiledPassStage { Stage = Stage(), ThreadGroupSize = (8, 8, 1) } ) );
		using var r = new BinaryReader( new MemoryStream( entry ) );
		r.ReadInt32();
		r.ReadInt32();
		r.ReadString();
		r.ReadInt32();
		var at = (int)r.BaseStream.Position;
		var length = r.ReadInt32();

		// The compressed payload cut short, its length written to match
		var cut = entry[..(at + 4 + length / 2)];
		BitConverter.GetBytes( length / 2 ).CopyTo( cut, at );
		Assert.IsFalse( ReadStage( cut, out _ ) );
	}

	/// <summary>An entry cut off anywhere, header or payload, misses rather than throws.</summary>
	[TestMethod]
	public void EntriesCutAnywhereMiss()
	{
		var entry = Entry( w => ShaderBinary.WritePassStage( w, new CompiledPassStage { Stage = Stage(), ThreadGroupSize = (8, 8, 1) } ) );
		for ( int i = 0; i < entry.Length; i++ )
			Assert.IsFalse( ReadStage( entry.AsMemory( 0, i ), out _ ), $"cut to {i} of {entry.Length} bytes" );
	}

	/// <summary>An entry in the middle of a larger buffer (as a <see cref="SlangOutput"/> holds them) reads only its own bytes.</summary>
	[TestMethod]
	public void EntriesWithinALargerBufferLoad()
	{
		var entry = Entry( w => ShaderBinary.WritePassStage( w, new CompiledPassStage { Stage = Stage(), ThreadGroupSize = (8, 8, 1) } ) );
		var buffer = new byte[entry.Length + 64];
		Array.Fill( buffer, (byte)0xCD );
		entry.CopyTo( buffer, 32 );

		Assert.IsTrue( ReadStage( buffer.AsMemory( 32, entry.Length ), out var stage ) );
		CollectionAssert.AreEqual( Stage().Spirv, stage.Stage.Spirv );
		Assert.IsFalse( ReadStage( buffer.AsMemory( 32, entry.Length - 1 ), out _ ), "one byte short" );
	}

	[TestMethod]
	public void OversizedCountsMissWithoutAllocating()
	{
		// A shader whose stage count is huge, or negative
		static void Header( BinaryWriter w )
		{
			w.Write( (byte)ShaderTier.Surface );
			w.Write( false );
			w.Write( false );
			w.Write( false );
			w.Write( false );
		}

		foreach ( var count in new[] { int.MaxValue, 1 << 24, -5 } )
		{
			var entry = Entry( w => { Header( w ); w.Write( count ); } );
			var (bytes, read) = Measure( () => ReadShader( entry, out _ ) );
			Assert.IsFalse( read, $"a stage count of {count}" );
			Assert.IsTrue( bytes < 4 << 20, $"a stage count of {count}: {bytes} bytes allocated" );
		}

		// A stage whose SPIR-V, bindings or binding annotation's floats claim far more than follows
		var spirv = Entry( w => { w.Write( (byte)StageKind.Pixel ); w.Write( false ); w.Write( 1 << 30 ); } );
		var bindings = Entry( w => { w.Write( (byte)StageKind.Pixel ); w.Write( false ); w.Write( 0 ); w.Write( 1 << 28 ); } );
		var floats = Entry( w =>
		{
			w.Write( (byte)StageKind.Pixel ); w.Write( false ); w.Write( 0 ); w.Write( 1 );
			w.Write( true ); w.Write( "b" ); w.Write( 0 ); w.Write( 0 ); w.Write( (byte)0 ); w.Write( 1 ); w.Write( (byte)0 );
			w.Write( true ); w.Write( false ); w.Write( 1 << 29 );
		} );
		foreach ( var (name, entry) in new[] { ("SPIR-V", spirv), ("bindings", bindings), ("floats", floats) } )
		{
			var (bytes, read) = Measure( () => ReadStage( entry, out _ ) );
			Assert.IsFalse( read, name );
			Assert.IsTrue( bytes < 4 << 20, $"{name}: {bytes} bytes allocated" );
		}
	}

	[TestMethod]
	public void PayloadsPastTheBudgetMiss()
	{
		// SPIR-V a byte longer than the budget, all of it there (it compresses to almost nothing)
		var length = ShaderBinary.MaxPayloadBytes + 1;
		var entry = Entry( w => { w.Write( (byte)StageKind.Pixel ); w.Write( false ); w.Write( length ); w.Write( new byte[length] ); } );
		Assert.IsFalse( ReadStage( entry, out _ ) );
	}
}
