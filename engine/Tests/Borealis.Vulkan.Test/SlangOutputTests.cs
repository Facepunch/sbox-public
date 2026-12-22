using Borealis.Backend;
using Borealis.Slang;
using System.Buffers.Binary;
using System.IO;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// The compiled file a <c>.slang</c> ships as (<see cref="SlangOutput"/>): what's kept read in memory stays within a budget
/// and a failed read isn't remembered; a file compiled for a shader API level this engine doesn't support is never used and
/// never current; writers of the same file don't collide; a truncated or corrupt file is rejected, never trusted;
/// the embedded source reads whatever format follows it, and a file from the format 6 writer still reads.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SlangOutputTests
{
	const string Text = "import sbox.surface.v1;\n\nstruct Rock : ISurface\n{\n\tfloat Glow;\n}\n";

	string folder;
	long budget;

	[TestInitialize]
	public void Lay()
	{
		folder = Path.Combine( Path.GetTempPath(), $"borealis-slangoutput-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		budget = SlangOutput.Budget;
		SlangOutput.Release();
	}

	[TestCleanup]
	public void Clear()
	{
		SlangOutput.Budget = budget;
		SlangOutput.Release();
		Directory.Delete( folder, true );
	}

	/// <summary>A cache entry (<see cref="ShaderCacheFile"/>) whose payload is <paramref name="size"/> random bytes, which don't compress.</summary>
	static byte[] Entry( int size )
	{
		var payload = new byte[size];
		new Random( size ).NextBytes( payload );
		return ShaderCacheFile.Write( "key", [], w => w.Write( payload ) );
	}

	/// <summary>A compiled file at <paramref name="name"/> with one entry, <c>stage</c>, of <paramref name="size"/> bytes.</summary>
	string Compiled( string name, int size = 16, int apiLevel = ShaderApi.Level )
	{
		var path = Path.Combine( folder, name );
		SlangOutput.Write( path, "test", Text, true, [], [new KeyValuePair<string, byte[]>( "stage", Entry( size ) )], null, [(Path.GetFileNameWithoutExtension( name ) + ".shader", Text)], apiLevel );
		return path;
	}

	[TestMethod]
	public void ArchiveAndCacheShareOneFileAcrossPathSpellings()
	{
		var path = Compiled( "shared.slang_c" );
		var archive = SlangOutput.OpenArchive( path );
		Assert.IsNotNull( archive );
		Assert.AreSame( archive, SlangOutput.At( Path.Combine( folder, ".", Path.GetFileName( path ) ) ) );
		Assert.AreEqual( new FileInfo( path ).Length, SlangOutput.HeldBytes );
	}

	[TestMethod]
	public void HeldFilesStayWithinTheBudget()
	{
		const int size = 1 << 20;
		SlangOutput.Budget = 3L * size;
		var paths = Enumerable.Range( 0, 8 ).Select( i => Compiled( $"game{i}.slang_c", size ) ).ToList();
		var first = SlangOutput.At( paths[0] );
		Assert.IsNotNull( first );
		foreach ( var path in paths ) Assert.IsNotNull( SlangOutput.At( path ) );

		Assert.IsTrue( SlangOutput.HeldBytes <= SlangOutput.Budget, $"held {SlangOutput.HeldBytes} bytes, budget {SlangOutput.Budget}" );
		Assert.IsTrue( SlangOutput.HeldBytes >= 2L * size, "the files asked for last are kept" );
		Assert.AreSame( SlangOutput.At( paths[^1] ), SlangOutput.At( paths[^1] ), "a file kept is read once" );

		var again = SlangOutput.At( paths[0] );
		Assert.AreNotSame( first, again, "the file asked for least recently was let go and is read again" );
		Assert.IsTrue( again.TryGet( "stage", out var bytes ) && bytes.Length > size );
		Assert.IsTrue( first.TryGet( "stage", out bytes ) && bytes.Length > size, "one let go still reads for whoever holds it" );
	}

	[TestMethod]
	public void FailedReadIsNotRemembered()
	{
		var path = Compiled( "held.slang_c" );
		using ( new FileStream( path, FileMode.Open, FileAccess.ReadWrite, FileShare.None ) )
		{
			Assert.IsNull( SlangOutput.At( path ), "held open by another writer: can't be read now" );
		}

		Assert.IsNotNull( SlangOutput.At( path ), "read once it's let go, the file unchanged" );
	}

	[TestMethod]
	public void UnsupportedLevelIsNeverUsedOrCurrent()
	{
		var paths = new DependencyPaths( [], folder );
		var current = SlangOutput.At( Compiled( "current.slang_c" ) );
		Assert.IsTrue( current.TryGet( "stage", out _ ) );
		Assert.IsTrue( current.Current( "test", Text, paths ) );

		foreach ( var level in new[] { ShaderApi.Oldest - 1, ShaderApi.Level + 1 } )
		{
			var path = Compiled( $"level{level}.slang_c", apiLevel: level );
			var output = SlangOutput.At( path );
			Assert.IsNull( output.Problem, "it reads" );
			Assert.AreEqual( level, output.ApiLevel );
			Assert.IsFalse( output.TryGet( "stage", out _ ), $"level {level}: its compiles aren't used" );
			Assert.IsFalse( output.Current( "test", Text, paths ), $"level {level}: it's compiled again" );
			Assert.AreEqual( RuntimeCompileCause.Stale, SlangOutput.MissCause( [output], "test", Text, "stage" ) );
			Assert.IsNull( SlangOutput.SourceOf( path, Path.Combine( folder, "out" ), out var problem ) );
			Assert.AreEqual( ShaderApi.LevelReason( level ), problem );
		}
	}

	[TestMethod]
	public void WritersOfOneFileDontCollide()
	{
		var path = Path.Combine( folder, "shared.slang_c" );
		var entries = new[] { new KeyValuePair<string, byte[]>( "stage", Entry( 64 << 10 ) ) };
		Parallel.For( 0, 64, new ParallelOptions { MaxDegreeOfParallelism = 16 }, _ => SlangOutput.Write( path, "test", Text, true, [], entries, null, [("shared.slang", Text)] ) );

		Assert.IsTrue( SlangOutput.At( path ) is { Problem: null, Count: 1 } output && output.TryGet( "stage", out _ ), "the file is whole" );
		CollectionAssert.AreEqual( new[] { "shared.slang_c" }, Directory.GetFiles( folder ).Select( Path.GetFileName ).ToArray(), "no temporary file is left" );

		Parallel.For( 0, 16, i => Assert.IsNotNull( SlangOutput.SourceOf( path, Path.Combine( folder, "out" ), out _ ) ) );
	}

	/// <summary>
	/// A compiled file anyone can make (a package's), cut short anywhere, with any four bytes set to an extreme or with
	/// random bytes changed: it reads or is rejected as corrupt, never throws, loops or makes anything past its size, and
	/// every entry it gives is a slice of it. Shipped alone, one cut short is rejected by name with the one message.
	/// </summary>
	[TestMethod]
	public void TruncatedOrCorruptFilesAreRejected()
	{
		var path = Path.Combine( folder, "whole.slang_c" );
		SlangOutput.Write( path, "test", Text, true, [("<m>/common.slangh", "hash")], [new( "a", Entry( 40 ) ), new( "b", Entry( 80 ) )], [1, 2, 3], [("whole.slang", Text), ("common.slangh", "// common\n")] );
		var whole = File.ReadAllBytes( path );
		Assert.IsTrue( SlangOutput.Read( whole ) is { Problem: null, Count: 2, Sources.Count: 2 } );

		var cases = new List<byte[]>();
		for ( int length = 0; length < whole.Length; length++ ) cases.Add( whole[..length] );
		foreach ( var value in new[] { -1, int.MinValue, int.MaxValue, 0x7FFFFFF0, whole.Length, 1 << 20 } )
		{
			for ( int at = 0; at + 4 <= whole.Length; at++ )
			{
				var bytes = (byte[])whole.Clone();
				BinaryPrimitives.WriteInt32LittleEndian( bytes.AsSpan( at ), value );
				cases.Add( bytes );
			}
		}

		var random = new Random( 1234 );
		for ( int i = 0; i < 2000; i++ )
		{
			var bytes = (byte[])whole.Clone();
			for ( int j = random.Next( 1, 5 ); j > 0; j-- ) bytes[random.Next( bytes.Length )] = (byte)random.Next( 256 );
			cases.Add( bytes );
		}

		foreach ( var bytes in cases )
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			var output = SlangOutput.Read( bytes );
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.IsTrue( allocated < (64 << 10) + 16L * bytes.Length, $"{allocated} bytes made reading {bytes.Length}" );
			if ( output.Problem is not null )
			{
				Assert.IsTrue( output.Count == 0 && output.Sources.Count == 0, output.Problem );
				continue;
			}

			foreach ( var key in new[] { "a", "b" } )
			{
				if ( output.TryGet( key, out var entry ) ) Assert.IsTrue( entry.Length < bytes.Length );
			}
		}

		var alone = Path.Combine( folder, "shaders", "broken.slang_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( alone ) );
		File.WriteAllBytes( alone, whole[..(whole.Length / 2)] );
		var errors = new List<string>();
		Assert.IsNull( CompiledAlone.SourceFor( alone[..^SlangOutput.Suffix.Length], folder, errors.Add, "test.package" ) );
		CollectionAssert.AreEqual( new[] { ShaderApi.Rejection( "shaders/broken.shader", "test.package", SlangOutput.Corrupt ) }, errors );
	}

	/// <summary>
	/// A compiled file as the format 6 writer made it (before the source had an envelope), kept as it was: the source text
	/// and level the rock surface was compiled from, an include beside it, a <c>stage</c> entry whose payload is 42, a
	/// dependency and declarations 7, 8, 9.
	/// </summary>
	const string Format6 = "U0xHQwYAAAACAAAAD2ZpeHR1cmV8c3VyZmFjZQEAAABAQUM5MDI3QzUyQTYxNEQ0Rjc0NzdGNEExOTFDQjZDQjVGQjg0RDIwMUY2NEYzREI1QUVDRUM1N0E5M0FEMDVFMwEBAAAAFjxtPi9yb2NrX2NvbW1vbi5zbGFuZ2gEMDEyMwEAAAA5AAAAU0JTQwIAAAAAAQAAABY8bT4vcm9ja19jb21tb24uc2xhbmdoBDAxMjMMAAAAeAHTYmBgAAAArAArAQAAAAVzdGFnZQAAAAADAAAABwgJAgAAAApyb2NrLnNsYW5nZ2ltcG9ydCBzYm94LnN1cmZhY2U7CiNpbmNsdWRlICJyb2NrX2NvbW1vbi5zbGFuZ2giCgpbTWF0ZXJpYWxdCnN0cnVjdCBSb2NrIDogSVN1cmZhY2UKewoJZmxvYXQgR2xvdzsKfQoScm9ja19jb21tb24uc2xhbmdoIXN0YXRpYyBjb25zdCBmbG9hdCBSb2NrR2xvdyA9IDI7Cg==";

	const string FixtureText = "import sbox.surface;\n#include \"rock_common.slangh\"\n\n[Material]\nstruct Rock : ISurface\n{\n\tfloat Glow;\n}\n";

	static bool Payload( ReadOnlyMemory<byte> bytes, out int value ) => ShaderCacheFile.TryRead( bytes, "", _ => null, ( r, _ ) => r.ReadInt32(), out value );

	/// <summary>The format 6 file still reads whole: its compiles, its source and its level.</summary>
	[TestMethod]
	public void Format6FileReads()
	{
		var output = SlangOutput.Read( Convert.FromBase64String( Format6 ) );
		Assert.IsNull( output.Problem );
		Assert.AreEqual( 1, output.ApiLevel );
		CollectionAssert.AreEqual( new[] { ("rock.slang", FixtureText), ("rock_common.slangh", "static const float RockGlow = 2;\n") }, output.Sources.ToArray() );
		Assert.IsTrue( output.TryGet( "stage", out var bytes ) && Payload( bytes, out var value ) && value == 42 );
		CollectionAssert.AreEqual( new byte[] { 7, 8, 9 }, output.DeclarationsOf( FixtureText ) );
	}

	/// <summary>
	/// The embedded source reads whatever comes after it: a format 6 file whose compiles are in another payload layout
	/// (<see cref="ShaderBinary.Format"/>), and a file of a later format than this engine's, still give their source and
	/// level, so a compiled file shipped alone compiles again from it; their compiles aren't used.
	/// </summary>
	[TestMethod]
	public void SourceReadsWhateverFollowsIt()
	{
		var old = Convert.FromBase64String( Format6 );
		BinaryPrimitives.WriteInt32LittleEndian( old.AsSpan( 8 ), ShaderBinary.Format + 1 );

		var path = Compiled( "later.slang_c" );
		var later = File.ReadAllBytes( path );
		Assert.AreEqual( ShaderBinary.Format, BinaryPrimitives.ReadInt32LittleEndian( later.AsSpan( 16 + BinaryPrimitives.ReadInt32LittleEndian( later.AsSpan( 12 ) ) ) ), "the payload layout follows the envelope" );
		var newerPayload = (byte[])later.Clone();
		BinaryPrimitives.WriteInt32LittleEndian( newerPayload.AsSpan( 16 + BinaryPrimitives.ReadInt32LittleEndian( later.AsSpan( 12 ) ) ), ShaderBinary.Format + 1 );
		var newerFormat = (byte[])later.Clone();
		BinaryPrimitives.WriteInt32LittleEndian( newerFormat.AsSpan( 4 ), BinaryPrimitives.ReadInt32LittleEndian( later.AsSpan( 4 ) ) + 1 );
		newerFormat = [.. newerFormat, 0xFF, 0xFE, 0xFD];

		foreach ( var (what, bytes, module) in new[] { ("format 6, another payload", old, "rock.slang"), ("another payload", newerPayload, "later.shader"), ("a later format", newerFormat, "later.shader") } )
		{
			var output = SlangOutput.Read( bytes );
			Assert.IsNull( output.Problem, what );
			Assert.AreEqual( ShaderApi.Level, output.ApiLevel, what );
			Assert.AreEqual( module, output.Sources[0].Name, what );
			Assert.AreEqual( 0, output.Count, $"{what}: its compiles aren't read" );
			Assert.IsFalse( output.TryGet( "stage", out _ ), what );
			Assert.IsFalse( output.Current( "test", Text, new DependencyPaths( [], folder ) ), what );

			var file = Path.Combine( folder, "alone", $"{Path.GetFileNameWithoutExtension( module )}.{what.Length}.slang_c" );
			Directory.CreateDirectory( Path.GetDirectoryName( file ) );
			File.WriteAllBytes( file, bytes );
			var source = SlangOutput.SourceOf( file, Path.Combine( folder, "out" ), out var problem );
			Assert.IsNotNull( source, $"{what}: {problem}" );
			Assert.AreEqual( output.Sources[0].Text, File.ReadAllText( source ), what );
		}
	}
}
