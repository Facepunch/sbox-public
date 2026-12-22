using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Source2.Materials;
using System.IO;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// Texture streaming in the game window (<see cref="TextureStreamer"/>): a texture's tail read from the start of its file,
/// its image swapped for the mips its draws ask for, and mips given back when the budget runs short.
/// </summary>
[TestClass]
[DoNotParallelize]
public class TextureStreamingTests : GpuTest
{
	/// <summary>A few of the core content's textures that stream: 2D, one slice, mips above a 64 KiB tail.</summary>
	static List<string> StreamingTextures( int count )
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );

		var found = new List<string>();
		foreach ( var file in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( file ).Length < 256 << 10 ) continue;
			if ( !TextureStreamer.Streams( TextureFile.Load( file ) ) ) continue;
			found.Add( Path.GetRelativePath( root, file ).Replace( '\\', '/' )[..^2] );
			if ( found.Count == count ) break;
		}

		if ( found.Count == 0 ) Missing.Content( "No streaming textures in the core content" );
		return found;
	}

	/// <summary>
	/// A tail read takes only the start of the file, decodes only the tail's mips (within 64 KiB), and they're the same as a
	/// whole read's; a read from a finer mip reads on to it.
	/// </summary>
	[TestMethod]
	public void TailReadsTheStartOfTheFile()
	{
		var content = ContentFiles.FindGame();
		foreach ( var path in StreamingTextures( 4 ) )
		{
			var whole = content.TryRead( path );
			var full = TextureFile.Read( whole );
			var tail = TextureStreamer.ReadMips( content, path, TextureFile.Tail );

			Assert.IsNotNull( tail, path );
			Assert.AreEqual( full.TailTop, tail.TopMip, path );
			Assert.IsTrue( tail.TopMip > 0, path );
			Assert.IsTrue( TextureFile.PrefixNeeded( whole, TextureFile.Tail ) < whole.Length, $"{path}: the tail is the whole file" );
			Assert.IsNull( tail.MipData[tail.TopMip - 1], path );

			long bytes = 0;
			for ( int mip = tail.TopMip; mip < tail.Mips; mip++ )
			{
				Assert.IsTrue( full.MipData[mip].AsSpan().SequenceEqual( tail.Mip( mip ) ), $"{path} mip {mip}" );
				bytes += tail.Mip( mip ).Length;
			}

			Assert.IsTrue( bytes <= TextureFile.TailBytes || tail.TopMip == tail.Mips - 1, $"{path}: tail of {bytes} bytes" );

			var finer = TextureStreamer.ReadMips( content, path, 1 );
			Assert.AreEqual( 1, finer.TopMip, path );
			Assert.IsTrue( full.MipData[1].AsSpan().SequenceEqual( finer.Mip( 1 ) ), path );
			tail.Release();
			finer.Release();
		}
	}

	/// <summary>
	/// Streaming a texture's mips in makes next to no garbage: its file is read into, and its mips decoded into, pooled
	/// arrays that go back once they're written, and the Zstandard decoder keeps its tables between mips. Before, a 2 MiB
	/// texture's build made its size again in garbage, much of it on the large object heap.
	/// </summary>
	[TestMethod]
	public void StreamedReadsAllocateLittle()
	{
		var content = ContentFiles.FindGame();
		var paths = StreamingTextures( 4 );

		// From an empty pool: one that earlier work (other tests' streaming) left full gives this test's sizes up to make room
		ContentBuffers.Clear();

		// Once each first: the pool fills and the decoder's tables are made
		foreach ( var path in paths ) TextureStreamer.ReadMips( content, path, 0 ).Release();

		foreach ( var path in paths )
		{
			var before = GC.GetAllocatedBytesForCurrentThread();
			var file = TextureStreamer.ReadMips( content, path, 0 );
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			var decoded = TextureStreamer.Bytes( file, 0 );
			file.Release();

			Assert.IsTrue( allocated < 4096, $"{path}: reading {decoded} bytes of mips allocated {allocated} bytes" );
		}

		Assert.IsTrue( ContentBuffers.KeptBytes > 0, "released mips went back to the pool" );
	}

	/// <summary>
	/// While <see cref="BackendDevice.LoadTexturesWhole"/> is set a material's texture has every mip at once and still
	/// streams; those loaded after start from their tails again.
	/// </summary>
	[TestMethod]
	public void AWholeLoadHasEveryMipAndStillStreams()
	{
		var paths = StreamingTextures( 2 );
		if ( paths.Count < 2 ) Missing.Content( "Needs two streaming textures" );
		using var backend = new BackendDevice( Device ) { StreamTextures = true, LoadTexturesWhole = true };
		var whole = (BackendTexture)backend.MaterialTextureFile( paths[0] );
		Assert.IsNotNull( whole.Stream );
		Assert.AreEqual( 0, whole.Stream.ResidentTop );
		Assert.AreEqual( whole.Width, Device.InfoOf( whole.Handle ).Width );

		backend.LoadTexturesWhole = false;
		var tail = (BackendTexture)backend.MaterialTextureFile( paths[1] );
		Assert.AreEqual( tail.Stream.TailTop, tail.Stream.ResidentTop );
		Device.WaitIdle();
	}

	/// <summary>
	/// A streamed material texture starts as its tail; a draw asking for every mip gets a new image of them all under the same
	/// handle, its materials' versions as they were; a budget too small for it gives them back, a mip a build, down to the tail.
	/// </summary>
	[TestMethod]
	public void AskedMipsSwapInAndGoBackUnderBudget()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		Assert.IsNotNull( stream );
		Assert.AreEqual( stream.TailTop, stream.ResidentTop );
		Assert.AreEqual( Math.Max( texture.Width >> stream.TailTop, 1 ), Device.InfoOf( texture.Handle ).Width );

		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
		var version = material.Version;
		var tail = texture.Handle;

		// Asked for in each frame, as draws ask
		for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop );
		SettleImage( backend, texture, texture.Width );
		Assert.AreEqual( texture.Width, Device.InfoOf( texture.Handle ).Width );
		Assert.AreEqual( texture.Mips, Device.InfoOf( texture.Handle ).Mips );
		Assert.AreEqual( tail, texture.Handle, "the handle stays through the swap" );
		Assert.AreEqual( version, material.Version, "so do its material's version: nothing naming it is made again" );
		Assert.IsFalse( backend.StreamingTextures );

		// A budget of a byte: mips given back down to the tail, which always stays
		backend.TextureBudgetBytes = 1;
		for ( int frame = 0; frame < 400 && stream.ResidentTop < stream.TailTop; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( stream.TailTop, stream.ResidentTop );
		SettleImage( backend, texture, Math.Max( texture.Width >> stream.TailTop, 1 ) );
		Assert.AreEqual( Math.Max( texture.Width >> stream.TailTop, 1 ), Device.InfoOf( texture.Handle ).Width );
		Device.WaitIdle();
	}

	[TestMethod]
	public void PackageTexturePromotesFromItsOwnArchive()
	{
		var paths = StreamingTextures( 2 );
		if ( paths.Count < 2 ) Missing.Content( "Need two streaming textures" );
		var game = ContentFiles.FindGame();
		var bytes = game.TryRead( paths[1] );
		var archive = VpkFileTests.Write( [(paths[0] + "_c", bytes, 32)] );
		using var package = Borealis.Source2.Resources.VpkFile.Open( "test.vpk", _ => new MemoryStream( archive, writable: false ) );
		using var backend = new BackendDevice( Device, game ) { StreamTextures = true };
		var content = new ContentFiles();
		content.AddPackage( package );
		using var texture = backend.ReadTexture( content, paths[0] );
		var full = TextureStreamer.ReadMips( game, paths[1], 0 );
		try
		{
			Assert.IsTrue( texture.Stream.ResidentTop > 0 );
			for ( int frame = 0; frame < 200 && texture.Stream.ResidentTop > 0; frame++ )
			{
				backend.AskTexture( texture, int.MaxValue );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.AreEqual( 0, texture.Stream.ResidentTop );
			Assert.AreEqual( full.ContentHash( 0 ), texture.Stream.ResidentHash );
			SettleImage( backend, texture, full.Width );
		}
		finally { full.Release(); }
	}

	/// <summary>Frames until a swapped-in image is the texture's (a swap waits for others to join it, <see cref="Device.ReplaceAfterFrames"/>).</summary>
	void SettleImage( BackendDevice backend, BackendTexture texture, int width )
	{
		for ( int frame = 0; frame < Device.ReplaceAfterFrames + 4 && Device.InfoOf( texture.Handle ).Width != width; frame++ ) backend.BeginFrame();
	}

	[System.Runtime.InteropServices.StructLayout( System.Runtime.InteropServices.LayoutKind.Sequential )]
	struct SlotConstants
	{
		public uint Target, First, Second, Third;
	}

	/// <summary>What a draw reads from a bindless slot: texel (0, 0) of mip 0 of the image it names now (the slots compute, which loads it).</summary>
	byte[] ReadSlot( int slot )
	{
		var info = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Slot target" );
		info.Usage |= TextureUsage.Storage;
		var target = Device.CreateTexture( info );
		using var stream = typeof( BorealisVulkanSample.SampleScene ).Assembly.GetManifestResourceStream( "slots.cs.spv" );
		var code = new byte[stream.Length];
		stream.ReadExactly( code );
		var shader = Device.CreateShader( code, "slots" );
		var pipeline = Device.CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs" } );

		var list = Device.BeginCommandList( QueueType.Graphics, "Read a slot" );
		list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.General, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
		list.SetPipeline( pipeline );
		list.PushConstants( new SlotConstants { Target = (uint)Device.StorageIndex( target ), First = (uint)slot } );
		list.Dispatch( 1, 1 );
		Device.Wait( Device.Submit( list ) );
		var bytes = ReadBack( target, ImageLayout.General );
		Device.Destroy( target );
		Device.Destroy( pipeline );
		Device.Destroy( shader );
		return bytes;
	}

	/// <summary>
	/// A streamed texture's new mips are swapped in under its bindless index, and what names it isn't made again: its
	/// material's version stays (a move on forgets and remakes every draw record the material has, and rebuilds plans: a burst
	/// of streaming did that a few hundred times a second), and a read of the slot gets the new image.
	/// </summary>
	[TestMethod]
	public void StreamedMipsKeepTheBindlessIndexAndTheMaterialVersion()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
		var (slot, version, layout) = (texture.BindlessIndex, material.Version, material.LayoutVersion);
		Assert.AreEqual( Math.Max( texture.Width >> stream.TailTop, 1 ), Device.InfoOf( texture.Handle ).Width );

		for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop );
		SettleImage( backend, texture, texture.Width );
		Assert.AreEqual( texture.Width, Device.InfoOf( texture.Handle ).Width, "the new image is the texture's" );
		Assert.AreEqual( slot, texture.BindlessIndex, "at the index it had" );
		Assert.AreEqual( version, material.Version );
		Assert.AreEqual( layout, material.LayoutVersion );

		var reference = TextureFile.Read( ContentFiles.FindGame().TryRead( path ) ).Create( Device, "Streamed reference" );
		CollectionAssert.AreEqual( ReadSlot( Device.BindlessIndex( reference ) ), ReadSlot( slot ), "a draw reading the index samples the new image" );
		Device.Destroy( reference );
		Device.WaitIdle();
	}

	/// <summary>
	/// A waiting replacement taken back (<see cref="Device.Withdraw"/>) only while it's the image waiting, and counted out once
	/// however it goes: taken back, or its texture destroyed first, when taking it back finds nothing and doesn't look the
	/// destroyed texture up.
	/// </summary>
	[TestMethod]
	public void AWithdrawnReplacementIsCountedOutOnce()
	{
		var after = Device.ReplaceAfterFrames;
		Device.ReplaceAfterFrames = 100000;
		try
		{
			TextureHandle Made( string name ) => Device.CreateTexture( TextureInfo.Texture2D( 64, 64, Format.RGBA8Unorm, name: name ) );
			var (replacing, replaced) = (Device.ReplacingBytes, Device.ReplacedBytes);

			// Taken back: only as the image waiting
			var live = Made( "Live" );
			var next = Made( "Next" );
			var other = Made( "Other" );
			Device.Replace( live, next );
			Assert.IsTrue( Device.ReplacingBytes > replacing && Device.ReplacedBytes > replaced, "counted while it waits" );
			Assert.IsFalse( Device.Withdraw( live, other ), "not the image waiting: nothing taken back" );
			Assert.IsTrue( Device.IsReplacingWith( live, next ) );
			Assert.IsTrue( Device.Withdraw( live, next ) );
			Assert.IsFalse( Device.IsReplacing( live ) );
			Assert.AreEqual( (replacing, replaced), (Device.ReplacingBytes, Device.ReplacedBytes), "counted out" );
			Assert.IsFalse( Device.Withdraw( live, next ), "once" );

			// Its texture destroyed first
			var gone = Made( "Gone" );
			var waiting = Made( "Waiting" );
			Device.Replace( gone, waiting );
			Device.Destroy( gone );
			Assert.IsFalse( Device.Withdraw( gone, waiting ), "nothing to take back" );
			Assert.AreEqual( (replacing, replaced), (Device.ReplacingBytes, Device.ReplacedBytes), "counted out once" );
			Device.Destroy( live );
			Device.Destroy( other );
			Device.WaitIdle();
		}
		finally
		{
			Device.ReplaceAfterFrames = after;
		}
	}

	/// <summary>
	/// A texture given another image (<see cref="Device.Replace"/>) keeps its handle and bindless slot and samples its old
	/// image until a frame swaps the new one in, when the slot names that; a second image before then takes the first's place,
	/// and a texture destroyed meanwhile takes its image with it.
	/// </summary>
	[TestMethod]
	public void ReplacedTextureKeepsItsSlotAndSwapsInTheNewImage()
	{
		var red = Device.CreateTexture( TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Replaced" ) );
		Device.WriteTexture( red, [255, 0, 0, 255] );
		var slot = Device.BindlessIndex( red );

		TextureHandle Made( byte r, byte g, byte b, string name )
		{
			var image = Device.CreateTexture( TextureInfo.Texture2D( 2, 2, Format.RGBA8Unorm, mips: 2, name: name ) );
			Device.WriteTexture( image, [r, g, b, 255, r, g, b, 255, r, g, b, 255, r, g, b, 255], 0, 0 );
			Device.WriteTexture( image, [r, g, b, 255], 1, 0 );
			return image;
		}

		var blue = Made( 0, 0, 255, "Superseded" );
		var green = Made( 0, 255, 0, "New" );
		Device.ReplaceAfterFrames = 0;
		Device.Replace( red, blue );
		Device.Replace( red, green );
		Assert.IsFalse( Device.IsAlive( blue ), "the second image takes the first's place" );
		Assert.IsTrue( Device.IsReplacing( red ) );
		CollectionAssert.AreEqual( new byte[] { 255, 0, 0, 255 }, ReadSlot( slot ), "work before the swap samples the old image" );
		Assert.AreEqual( 1, Device.InfoOf( red ).Width );

		Device.BeginFrame();
		Assert.IsFalse( Device.IsReplacing( red ) );
		Assert.AreEqual( slot, Device.BindlessIndex( red ), "the slot stays" );
		Assert.AreEqual( 2, Device.InfoOf( red ).Width );
		Assert.AreEqual( 2, Device.InfoOf( red ).Mips );
		CollectionAssert.AreEqual( new byte[] { 0, 255, 0, 255 }, ReadSlot( slot ), "work after it samples the new" );

		var gone = Made( 255, 255, 255, "Of a destroyed texture" );
		Device.Replace( red, gone );
		Device.Destroy( red );
		Device.BeginFrame();
		Assert.IsFalse( Device.IsAlive( gone ), "the new image of a destroyed texture goes with it" );
		Device.WaitIdle();
	}

	/// <summary>
	/// Behind a loading screen (<see cref="BackendDevice.Loading"/>) a build's mips go up together once read, where a frame's
	/// upload budget otherwise spreads them over frames.
	/// </summary>
	[TestMethod]
	public void WhileLoadingBuildsUploadInOneFrame()
	{
		foreach ( var loading in new[] { false, true } )
		{
			var path = StreamingTextures( 1 )[0];
			using var backend = new BackendDevice( Device ) { StreamTextures = true, Loading = loading };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			backend.Streamer.UploadBytesPerFrame = 1;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

			// Asked for, its build started, and its file read
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Assert.AreEqual( 1, backend.Streamer.BuildsInFlight, $"loading {loading}" );
			for ( int i = 0; i < 400 && stream.Building is { Read.IsCompleted: false }; i++ ) Thread.Sleep( 5 );

			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Assert.AreEqual( loading, stream.ResidentTop == 0, $"loading {loading}: resident from mip {stream.ResidentTop} after one upload" );
			Device.WaitIdle();
		}
	}

	/// <summary>
	/// A file that holds only its coarser mips (a package's web texture comes without its two finest, though its header lists
	/// them) reads as the mips it has, and loads as a texture of that size: it threw "Texture data ends before mip 1", which
	/// left Resource Haven's terrain with no materials (black).
	/// </summary>
	[TestMethod]
	public void FilesWithOnlyTheirCoarserMipsLoad()
	{
		var path = StreamingTextures( 1 )[0];
		var game = ContentFiles.FindGame();
		var whole = game.TryRead( path );
		var full = TextureFile.Read( whole );
		Assert.IsTrue( full.Mips > 3, path );

		var cut = whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, 2 ) ).ToArray();
		var read = TextureFile.Read( cut );
		Assert.AreEqual( 2, read.TopMip, path );
		Assert.IsNull( read.MipData[1], path );
		for ( int mip = 2; mip < full.Mips; mip++ ) Assert.IsTrue( full.MipData[mip].AsSpan().SequenceEqual( read.Mip( mip ) ), $"{path} mip {mip}" );

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-coarse-{Guid.NewGuid():N}" );
		var copy = Path.Combine( folder, path + "_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
		File.WriteAllBytes( copy, cut );
		try
		{
			using var backend = new BackendDevice( Device, new ContentFiles( [folder, .. game.Roots] ) );
			var texture = backend.LoadTexture( path );
			Assert.IsTrue( texture.IsValid, path );
			Assert.AreEqual( full.Width, texture.Width, $"{path}: described at its file's size, as a streamed texture is" );
			var image = Device.InfoOf( BackendDevice.Unwrap( texture ).Texture );
			Assert.AreEqual( Math.Max( full.Width >> 2, 1 ), image.Width, $"{path}: its image holds the mips from 2" );
			Assert.AreEqual( full.Mips - 2, image.Mips, path );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A texture file that isn't one (a Git LFS pointer left by a checkout without the object) throws, naming the file, the
	/// first time it's asked for, then draws as the placeholder: it isn't read and thrown again every frame (Flatgrass's
	/// envmaps on a Linux checkout threw 1,900 times a second through the cubemaps asking each frame).
	/// </summary>
	[TestMethod]
	public void UnreadableTextureThrowsOnceThenIsThePlaceholder()
	{
		const string path = "materials/test/lfs_pointer_for_test.vtex";
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pointer-{Guid.NewGuid():N}" );
		var file = Path.Combine( folder, path + "_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( file ) );
		File.WriteAllText( file, "version https://git-lfs.github.com/spec/v1\noid sha256:3f5ffd9d7e0000000000000000000000000000000000000000000000000000\nsize 1048576\n" );
		try
		{
			using var backend = new BackendDevice( Device, new ContentFiles( folder ) );
			var thrown = Assert.ThrowsException<InvalidDataException>( () => backend.LoadTexture( path ) );
			StringAssert.Contains( thrown.Message, path, "the report names the file" );

			for ( int frame = 0; frame < 3; frame++ )
			{
				var texture = backend.LoadTextureAsync( path, out var pending );
				Assert.IsFalse( pending, "nothing to wait for" );
				Assert.IsTrue( texture.IsValid, "the placeholder" );
				Assert.AreSame( texture, backend.LoadTexture( path ), "the same placeholder each time" );
			}

			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A file that gives its tail but not its finer mips (cut short after the tail was read) is read for them once, not again
	/// every frame: the texture keeps its tail.
	/// </summary>
	[TestMethod]
	public void UnreadableMipsAreNotReadEveryFrame()
	{
		var path = StreamingTextures( 1 )[0];
		var game = ContentFiles.FindGame();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-stream-{Guid.NewGuid():N}" );
		var copy = Path.Combine( folder, path + "_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
		File.Copy( game.Find( path ), copy );
		try
		{
			using var backend = new BackendDevice( Device, new ContentFiles( [folder, .. game.Roots] ) ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			Assert.IsNotNull( stream );

			// Only the tail's bytes are left
			var tailBytes = TextureFile.PrefixNeeded( File.ReadAllBytes( copy ), TextureFile.Tail );
			using ( var file = new FileStream( copy, FileMode.Open ) ) file.SetLength( tailBytes );
			Assert.IsNull( TextureStreamer.ReadMips( backend.Content, path, 0 ) );

			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
			for ( int frame = 0; frame < 60; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 2 );
			}

			Assert.AreEqual( stream.TailTop, stream.ResidentTop );
			Assert.IsTrue( backend.Streamer.BuildsStarted <= stream.TailTop, $"{backend.Streamer.BuildsStarted} builds for {stream.TailTop} mips above the tail" );
			Assert.IsTrue( backend.Streamer.ReadFailures >= 1 );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A package's web texture whose file on disk holds only its tail, found through the engine's file system: a build of its
	/// finer mips fails, and it keeps its tail. Once the download completes (the whole file beside it, <c>.resident</c>), its
	/// file is found again and the same texture, in the same bindless slot, reaches its finest mip: the failed mip isn't a
	/// limit for good, nor is the file it was first found in.
	/// </summary>
	[TestMethod]
	public void UnreadableMipsAreReadOnceTheirDownloadCompletes()
	{
		var path = StreamingTextures( 1 )[0];
		var game = ContentFiles.FindGame();
		var whole = File.ReadAllBytes( game.Find( path ) );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-download-{Guid.NewGuid():N}" );
		var empty = Path.Combine( folder, "empty" );
		var copy = Path.Combine( folder, "download", path + "_c" );
		Directory.CreateDirectory( empty );
		Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
		File.WriteAllBytes( copy, whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, TextureFile.Tail ) ).ToArray() );
		try
		{
			var content = new ContentFiles( empty ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, "download", name ) : null };
			using var backend = new BackendDevice( Device, content ) { StreamTextures = true };
			backend.Streamer.WindowFrames = 4;
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			Assert.IsNotNull( stream );
			var slot = Device.BindlessIndex( BackendDevice.Unwrap( texture ).Texture );
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

			void Frames( Func<bool> until )
			{
				for ( int frame = 0; frame < 400 && !until(); frame++ )
				{
					backend.AskTextures( material, TextureSizes.All );
					backend.BeginFrame();
					Thread.Sleep( 2 );
				}
			}

			// Only the tail is downloaded: the finer mips can't be read
			Frames( () => backend.Streamer.ReadFailures > 0 && stream.Building is null );
			Assert.IsTrue( backend.Streamer.ReadFailures >= 1 );
			Assert.AreEqual( stream.TailTop, stream.ResidentTop );

			// The download completes
			File.WriteAllBytes( copy + ".resident", whole );
			Frames( () => stream.ResidentTop == 0 );
			Assert.AreEqual( 0, stream.ResidentTop, "it reaches its finest mip" );
			Assert.IsTrue( backend.Streamer.UnreadableRetried >= 1 );
			Assert.AreSame( texture, backend.MaterialTextureFile( path ), "the same texture" );
			Assert.AreEqual( slot, Device.BindlessIndex( BackendDevice.Unwrap( texture ).Texture ), "in the same slot" );
			LiveImageIsTheWholeFile( backend, texture, whole );

			// The recheck's snapshot keeps nothing once it's done
			for ( int i = 0; i < 400 && backend.Streamer.Rechecking; i++ ) Thread.Sleep( 5 );
			Assert.AreEqual( 0, backend.Streamer.RecheckingHeld, "the recheck keeps no texture" );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	// Once the image with every mip has swapped in, the live image holds the file's mip 0, byte for byte
	void LiveImageIsTheWholeFile( BackendDevice backend, BackendTexture texture, byte[] whole )
	{
		var full = TextureFile.Read( whole );
		SettleImage( backend, texture, texture.Width );
		var info = Device.InfoOf( texture.Handle );
		Assert.AreEqual( full.Mips, info.Mips, "the live image has every mip" );
		Assert.IsTrue( ReadMip( texture.Handle, 0 ).AsSpan().SequenceEqual( full.Mip( 0 ) ), "its mip 0 is the file's" );
	}

	/// <summary>
	/// A download that completes while a failed build's read is being recorded: the texture's <c>.resident</c> holds only
	/// its coarser mips when the build reads it, and the whole file by the time the failure is noted. The failure keeps the
	/// length the file had when it was read, so the recheck sees it grew and the texture reaches its finest mip, in its
	/// live image; noting the file as it is afterwards would take the whole file as what couldn't be read, for good.
	/// </summary>
	[TestMethod]
	public void ADownloadCompletingAsAReadFailsIsTriedAgain()
	{
		var path = StreamingTextures( 1 )[0];
		var game = ContentFiles.FindGame();
		var whole = File.ReadAllBytes( game.Find( path ) );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-download-{Guid.NewGuid():N}" );
		var empty = Path.Combine( folder, "empty" );
		var copy = Path.Combine( folder, "download", path + "_c" );
		var resident = copy + ".resident";
		Directory.CreateDirectory( empty );
		Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
		File.WriteAllBytes( copy, whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, TextureFile.Tail ) ).ToArray() );
		File.WriteAllBytes( resident, whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, 1 ) ).ToArray() );
		var completed = 0;
		TextureStreamer.ReadForTests = file =>
		{
			if ( file == resident && Interlocked.Exchange( ref completed, 1 ) == 0 ) File.WriteAllBytes( resident, whole );
		};

		try
		{
			var content = new ContentFiles( empty ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, "download", name ) : null };
			using var backend = new BackendDevice( Device, content ) { StreamTextures = true };
			backend.Streamer.WindowFrames = 4;
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			Assert.IsNotNull( stream );
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

			for ( int frame = 0; frame < 400 && stream.ResidentTop != 0; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 2 );
			}

			Assert.AreEqual( 1, completed, "the download completed as the build's read was noted" );
			Assert.IsTrue( backend.Streamer.ReadFailures >= 1, "the build that read the partial file failed" );
			Assert.AreEqual( 0, stream.ResidentTop, "it reaches its finest mip" );
			LiveImageIsTheWholeFile( backend, texture, whole );
			Device.WaitIdle();
		}
		finally
		{
			TextureStreamer.ReadForTests = null;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A read of a <c>.resident</c> that holds only coarser mips, with the download completing just before each of the
	/// reader's reads in turn: the read either gives the mips, or fails noting a length whose bytes it looked at, never the
	/// whole file's length without having looked at it (which the recheck would take as unchanged, so the mips stay
	/// unreadable for good).
	/// </summary>
	[TestMethod]
	public void AFailedReadNotesTheLengthOfWhatItLookedAt()
	{
		var path = StreamingTextures( 1 )[0];
		var game = ContentFiles.FindGame();
		var whole = File.ReadAllBytes( game.Find( path ) );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-download-{Guid.NewGuid():N}" );
		var empty = Path.Combine( folder, "empty" );
		var copy = Path.Combine( folder, "download", path + "_c" );
		var resident = copy + ".resident";
		Directory.CreateDirectory( empty );
		Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
		var partial = whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, 1 ) ).ToArray();
		Assert.IsTrue( partial.Length > 16384, $"{path}: its coarser mips need more than the first read" );
		var content = new ContentFiles( empty ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, "download", name ) : null };
		try
		{
			for ( int completeBefore = 1; completeBefore <= 5; completeBefore++ )
			{
				File.WriteAllBytes( copy, whole.AsSpan( 0, (int)TextureFile.PrefixNeeded( whole, TextureFile.Tail ) ).ToArray() );
				File.WriteAllBytes( resident, partial );
				var at = completeBefore;
				TextureStreamer.PrefixReadForTests = ( read, index ) =>
				{
					if ( read == path && index == at ) File.WriteAllBytes( resident, whole );
				};

				string source = null;
				var file = TextureStreamer.ReadMips( content, path, 0, ref source, out var length );
				if ( file is not null )
				{
					Assert.AreEqual( 0, file.TopMip, $"completed before read {at}" );
					file.Release();
					continue;
				}

				Assert.AreNotEqual( (long)whole.Length, length, $"completed before read {at}: failed at the whole file's length without reading it" );
				Assert.AreEqual( (long)partial.Length, length, $"completed before read {at}: the length it noted is the file it read" );
			}
		}
		finally
		{
			TextureStreamer.PrefixReadForTests = null;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The engine's downloader publishes a web texture's <c>.resident</c> by removing the old one and renaming the new one
	/// over it, while a stream may be reading the old: the reader's handle lets that happen (on Windows a handle shared only
	/// for reading stops it; elsewhere it always goes), and the next read sees the new file.
	/// </summary>
	[TestMethod]
	public void ADownloadIsPublishedOverAFileBeingRead()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-publish-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		var resident = Path.Combine( folder, "texture.vtex_c.resident" );
		File.WriteAllBytes( resident, new byte[100] );
		File.WriteAllBytes( resident + ".tmp", new byte[300] );
		try
		{
			using ( var reading = ContentFiles.OpenShared( resident ) )
			{
				File.Delete( resident );
				File.Move( resident + ".tmp", resident );
				Assert.AreEqual( 100, RandomAccess.GetLength( reading ), "the reader keeps reading what it opened" );
			}

			Assert.AreEqual( 300, new FileInfo( resident ).Length, "the download is published" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A texture growing in steps (its tail, then a coarser mip, then all of them) takes the mips it holds from its image
	/// on the GPU (<see cref="TextureStreamer.CopyResidentMips"/>) and writes only the finer ones from its file, and the
	/// image it ends with is every mip of the file, byte for byte. Off, every mip is written from the file.
	/// </summary>
	[TestMethod]
	public void GrowthCopiesTheMipsItHolds()
	{
		// A texture whose mips are stored compressed: one that decodes, so what's left undecoded shows
		var content = ContentFiles.FindGame();
		var path = StreamingTextures( 400 ).FirstOrDefault( p => TextureFile.Read( content.TryRead( p ) ).DecodedBytes > 0 );
		if ( path is null ) Missing.Content( "No streaming texture stored compressed" );
		var full = TextureFile.Read( content.TryRead( path ) );
		foreach ( var copy in new[] { true, false } )
		{
			using var backend = new BackendDevice( Device ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			var streamer = backend.Streamer;
			streamer.CopyResidentMips = copy;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

			// A step at a time: the mip above the tail first, swapped in, then every mip. Each step copies exactly the mips the
			// texture held and writes exactly the finer ones (or, copies off, writes them all)
			foreach ( var top in new[] { stream.TailTop - 1, 0 } )
			{
				var held = stream.ResidentTop;
				var (written, copied, decoded) = (streamer.WrittenBytes, streamer.CopiedBytes, streamer.DecodedBytes);
				for ( int frame = 0; frame < 200 && stream.ResidentTop > top; frame++ )
				{
					backend.AskTextures( material, Math.Max( stream.MaxSide >> top, 1 ) );
					backend.BeginFrame();
					Thread.Sleep( 5 );
				}

				Assert.AreEqual( top, stream.ResidentTop, $"copy {copy}" );
				Assert.AreEqual( copy ? MipsBytes( full, held, full.Mips ) : 0, streamer.CopiedBytes - copied, $"copy {copy}: bytes copied growing to mip {top}" );
				Assert.AreEqual( copy ? MipsBytes( full, top, held ) : MipsBytes( full, top, full.Mips ), streamer.WrittenBytes - written, $"copy {copy}: bytes written growing to mip {top}" );
				Assert.IsTrue( streamer.DecodedBytes - decoded <= streamer.WrittenBytes - written, $"copy {copy}: decoded {streamer.DecodedBytes - decoded} bytes, no more than those written" );
				SettleImage( backend, texture, Math.Max( texture.Width >> top, 1 ) );
			}

			Assert.AreEqual( copy, streamer.MipsCopied > 0, $"copy {copy}: {streamer.MipsCopied} mips copied" );
			var info = Device.InfoOf( texture.Handle );
			Assert.AreEqual( full.Mips, info.Mips );
			for ( int mip = 0; mip < full.Mips; mip++ ) Assert.IsTrue( ReadMip( texture.Handle, mip ).AsSpan().SequenceEqual( full.Mip( mip ) ), $"copy {copy}: mip {mip}" );
			Device.WaitIdle();
		}
	}

	// Bytes of a file's mips from first up to (not including) end
	static long MipsBytes( TextureFile file, int first, int end )
	{
		long bytes = 0;
		for ( int mip = first; mip < end; mip++ ) bytes += file.MipBytes( mip );
		return bytes;
	}

	/// <summary>
	/// A texture asked to grow while its last swap still waits (<see cref="Device.ReplaceAfterFrames"/>): its image isn't yet the
	/// one its resident mips say, so nothing is copied from it; every mip is written from the file, and the image it ends with
	/// is the file's.
	/// </summary>
	[TestMethod]
	public void GrowthWhileASwapWaitsWritesEveryMip()
	{
		var content = ContentFiles.FindGame();
		var path = StreamingTextures( 1 )[0];
		var full = TextureFile.Read( content.TryRead( path ) );
		var after = Device.ReplaceAfterFrames;
		try
		{
			using var backend = new BackendDevice( Device ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			var streamer = backend.Streamer;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
			Device.ReplaceAfterFrames = 100_000;

			// The mip above the tail, its swap left waiting
			for ( int frame = 0; frame < 200 && stream.ResidentTop > stream.TailTop - 1; frame++ )
			{
				backend.AskTextures( material, Math.Max( stream.MaxSide >> (stream.TailTop - 1), 1 ) );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.IsTrue( Device.IsReplacing( texture.Handle ), "its swap waits" );
			var (written, copied) = (streamer.WrittenBytes, streamer.CopiedBytes);
			for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.AreEqual( 0, stream.ResidentTop );
			Assert.AreEqual( 0, streamer.CopiedBytes - copied, "nothing copied from an image that isn't the resident one yet" );
			Assert.AreEqual( MipsBytes( full, 0, full.Mips ), streamer.WrittenBytes - written, "every mip written" );

			Device.ReplaceAfterFrames = after;
			SettleImage( backend, texture, texture.Width );
			for ( int mip = 0; mip < full.Mips; mip++ ) Assert.IsTrue( ReadMip( texture.Handle, mip ).AsSpan().SequenceEqual( full.Mip( mip ) ), $"mip {mip}" );
			Device.WaitIdle();
		}
		finally
		{
			Device.ReplaceAfterFrames = after;
		}
	}

	/// <summary>
	/// A texture's file rebuilt between its tail being made and its growth, the same size and format but other pixels: its
	/// growth copies nothing from the image of the old file's tail, and every mip it ends with is the new file's.
	/// </summary>
	[TestMethod]
	public void GrowthAfterTheFileIsRebuiltCopiesNothing()
	{
		var game = ContentFiles.FindGame();
		var paths = StreamingTextures( 400 );
		string first = null, second = null;
		for ( int i = 0; i < paths.Count && second is null; i++ )
		{
			var a = TextureFile.Read( game.TryRead( paths[i] ) );
			for ( int j = i + 1; j < paths.Count; j++ )
			{
				var b = TextureFile.Read( game.TryRead( paths[j] ) );
				if ( a.Width != b.Width || a.Height != b.Height || a.Format != b.Format || a.Mips != b.Mips || a.TailTop != b.TailTop ) continue;
				if ( a.Mip( a.TailTop ).SequenceEqual( b.Mip( b.TailTop ) ) ) continue;
				(first, second) = (paths[i], paths[j]);
				break;
			}
		}

		if ( second is null ) Missing.Content( "No two streaming textures alike but for their pixels" );
		var rebuilt = File.ReadAllBytes( game.Find( second ) );
		var expected = TextureFile.Read( rebuilt );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-rebuilt-{Guid.NewGuid():N}" );
		var file = Path.Combine( folder, first + "_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( file ) );
		File.WriteAllBytes( file, File.ReadAllBytes( game.Find( first ) ) );
		try
		{
			var content = new ContentFiles( Path.Combine( folder, "empty" ) ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, name ) : null };
			Directory.CreateDirectory( Path.Combine( folder, "empty" ) );
			using var backend = new BackendDevice( Device, content ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( first );
			var stream = texture.Stream;
			Assert.AreEqual( stream.TailTop, stream.ResidentTop );
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

			// Rebuilt: the same path, size and format, the other texture's pixels
			File.WriteAllBytes( file, rebuilt );
			for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.AreEqual( 0, stream.ResidentTop );
			Assert.AreEqual( 0, backend.Streamer.MipsCopied, "the old file's tail isn't copied into the new file's image" );
			SettleImage( backend, texture, texture.Width );
			for ( int mip = 0; mip < expected.Mips; mip++ ) Assert.IsTrue( ReadMip( texture.Handle, mip ).AsSpan().SequenceEqual( expected.Mip( mip ) ), $"mip {mip}" );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A texture whose file is rebuilt with a bad compressed mip among those it holds: its growth can't copy them (the file
	/// no longer stores what the image was made from), the worker decodes them, finds the bad one, and the build fails. The
	/// frame isn't failed, the texture keeps the image it has, and the build's image is let go.
	/// </summary>
	[TestMethod]
	public void ARebuiltFileWithABadHeldMipFailsTheBuildNotTheFrame()
	{
		var game = ContentFiles.FindGame();
		string path = null;
		byte[] whole = null;
		foreach ( var candidate in StreamingTextures( 400 ) )
		{
			var bytes = File.ReadAllBytes( game.Find( candidate ) );
			var file = TextureFile.Read( bytes );
			var held = TextureFile.StoredMips( bytes )[file.TailTop - 1];
			if ( held.Stored >= held.Size || held.Stored < 64 ) continue;
			(path, whole) = (candidate, bytes);
			break;
		}

		if ( path is null ) Missing.Content( "No streaming texture with a compressed mip above its tail" );
		var top = TextureFile.Read( whole ).TailTop - 1;
		var mip = TextureFile.StoredMips( whole )[top];
		var corrupt = whole.ToArray();
		corrupt.AsSpan( mip.Position + 8, mip.Stored - 16 ).Fill( 0xff );

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-badmip-{Guid.NewGuid():N}" );
		var copy = Path.Combine( folder, path + "_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( copy ) );
		Directory.CreateDirectory( Path.Combine( folder, "empty" ) );
		File.WriteAllBytes( copy, whole );
		try
		{
			var content = new ContentFiles( Path.Combine( folder, "empty" ) ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, name ) : null };
			using var backend = new BackendDevice( Device, content ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

			// Held: the mip above the tail, swapped in
			for ( int frame = 0; frame < 200 && stream.ResidentTop > top; frame++ )
			{
				backend.AskTextures( material, Math.Max( stream.MaxSide >> top, 1 ) );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.AreEqual( top, stream.ResidentTop );
			SettleImage( backend, texture, Math.Max( texture.Width >> top, 1 ) );
			var width = Device.InfoOf( texture.Handle ).Width;
			var incoming = backend.Uploads.HeldIncomingBytes;

			// Rebuilt with that mip bad: every frame begins, and the build fails
			File.WriteAllBytes( copy, corrupt );
			var failures = backend.Streamer.ReadFailures;
			for ( int frame = 0; frame < 200 && backend.Streamer.ReadFailures == failures; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.IsTrue( backend.Streamer.ReadFailures > failures, "the build failed" );
			for ( int frame = 0; frame < 4; frame++ ) backend.BeginFrame();
			Assert.AreEqual( failures + 1, backend.Streamer.ReadFailures, "no retries of the same damaged mips" );
			Assert.AreEqual( top, stream.ResidentTop, "it keeps the mips it holds" );
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, "and the image it has" );
			Assert.IsNull( stream.Building );
			Assert.AreEqual( incoming, backend.Uploads.HeldIncomingBytes, "the build's image is let go" );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A texture's file rebuilt in another format between its tail being made and its growth: the new image can't take the
	/// live one's place, so the build fails before anything is counted. The frame isn't failed, the texture keeps the image,
	/// mips and resident bytes it has, and the build's image is let go.
	/// </summary>
	[TestMethod]
	public void ARebuiltFileInAnotherFormatFailsTheBuildNotTheFrame()
	{
		var game = ContentFiles.FindGame();
		var paths = StreamingTextures( 400 );
		string first = null, second = null;
		for ( int i = 0; i < paths.Count && second is null; i++ )
		{
			var a = TextureFile.Read( game.TryRead( paths[i] ) );
			for ( int j = i + 1; j < paths.Count; j++ )
			{
				var b = TextureFile.Read( game.TryRead( paths[j] ) );
				if ( a.Width != b.Width || a.Height != b.Height || a.Mips != b.Mips || a.TailTop != b.TailTop || a.Format == b.Format ) continue;
				(first, second) = (paths[i], paths[j]);
				break;
			}
		}

		if ( second is null ) Missing.Content( "No two streaming textures alike but for their format" );
		var original = File.ReadAllBytes( game.Find( first ) );
		var tailFile = TextureFile.Read( original );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-reformat-{Guid.NewGuid():N}" );
		var file = Path.Combine( folder, first + "_c" );
		Directory.CreateDirectory( Path.GetDirectoryName( file ) );
		Directory.CreateDirectory( Path.Combine( folder, "empty" ) );
		File.WriteAllBytes( file, original );
		try
		{
			var content = new ContentFiles( Path.Combine( folder, "empty" ) ) { Resolve = name => name.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ? Path.Combine( folder, name ) : null };
			using var backend = new BackendDevice( Device, content ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( first );
			var stream = texture.Stream;
			Assert.AreEqual( stream.TailTop, stream.ResidentTop );
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
			backend.BeginFrame();
			var width = Device.InfoOf( texture.Handle ).Width;
			var resident = backend.Streamer.ResidentBytes;
			var textureBytes = stream.ResidentBytes;
			var incoming = backend.Uploads.HeldIncomingBytes;

			// Rebuilt: the same path and size, another format
			File.WriteAllBytes( file, File.ReadAllBytes( game.Find( second ) ) );
			var failures = backend.Streamer.ReadFailures;
			for ( int frame = 0; frame < 200 && backend.Streamer.ReadFailures == failures; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.IsTrue( backend.Streamer.ReadFailures > failures, "the build failed" );

			// Each finer mip than the tail is tried and fails once; the file isn't read again after that while it's unchanged
			for ( int frame = 0; frame < 400 && (stream.Unreadable < stream.TailTop - 1 || stream.Building is not null); frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			Assert.AreEqual( stream.TailTop - 1, stream.Unreadable );
			failures = backend.Streamer.ReadFailures;
			var retried = backend.Streamer.UnreadableRetried;
			for ( int frame = 0; frame < Device.ReplaceAfterFrames + 4 + 2 * backend.Streamer.WindowFrames; frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 2 );
			}

			Assert.AreEqual( retried, backend.Streamer.UnreadableRetried, "a rejected build isn't made again from the same file" );
			Assert.AreEqual( failures, backend.Streamer.ReadFailures );
			Assert.IsNull( stream.Building );
			Assert.AreEqual( stream.TailTop, stream.ResidentTop, "it keeps the mips it holds" );
			Assert.AreEqual( textureBytes, stream.ResidentBytes );
			Assert.AreEqual( resident, backend.Streamer.ResidentBytes, "nothing is counted for the rejected build" );
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, "and the image it has" );
			Assert.IsFalse( Device.IsReplacing( texture.Handle ), "nothing waits to be swapped in" );
			Assert.AreEqual( incoming, backend.Uploads.HeldIncomingBytes, "the build's image is let go" );
			Assert.IsTrue( ReadMip( texture.Handle, 0 ).AsSpan().SequenceEqual( tailFile.Mip( stream.TailTop ) ), "the image still holds the old file's tail" );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>Copies between mips (<see cref="Device.CopyMips"/>) that Vulkan doesn't allow are refused before anything is recorded: into the texture itself, or with a multisampled end.</summary>
	[TestMethod]
	public void CopyMipsRefusesInvalidCopies()
	{
		var single = Device.CreateTexture( TextureInfo.Texture2D( 64, 64, Format.RGBA8Unorm, name: "Single" ) );
		var info = TextureInfo.Texture2D( 64, 64, Format.RGBA8Unorm, name: "Multisampled" );
		info.Samples = 4;
		info.Usage = TextureUsage.ColorTarget | TextureUsage.Sampled | TextureUsage.CopySource | TextureUsage.CopyDestination;
		var multi = Device.CreateTexture( info );
		Assert.ThrowsException<ArgumentException>( () => Device.CopyMips( single, ImageLayout.ShaderRead, 0, single, 0, 1 ) );
		Assert.ThrowsException<ArgumentException>( () => Device.CopyMips( single, ImageLayout.ShaderRead, 0, multi, 0, 1 ) );
		Assert.ThrowsException<ArgumentException>( () => Device.CopyMips( multi, ImageLayout.ShaderRead, 0, single, 0, 1 ) );
		Device.Destroy( single );
		Device.Destroy( multi );
		Device.WaitIdle();
	}

	// One mip of a sampled texture, read back
	byte[] ReadMip( TextureHandle texture, int mip )
	{
		var info = Device.InfoOf( texture );
		var size = (long)info.Format.RowPitch( Math.Max( info.Width >> mip, 1 ) ) * info.Format.Rows( Math.Max( info.Height >> mip, 1 ) );
		var buffer = Device.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "Mip readback" } );
		var list = Device.BeginCommandList( QueueType.Graphics, "Read a mip" );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.ShaderRead, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = mip, MipCount = 1, LayerCount = 1 } );
		list.CopyTextureToBuffer( texture, mip, 0, buffer );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.CopySource, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = mip, MipCount = 1, LayerCount = 1 } );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );
		var data = Device.Map( buffer ).ToArray();
		Device.Destroy( buffer );
		return data;
	}

	/// <summary>
	/// A mip larger than a frame's share of the uploads (<see cref="TextureStreamer.UploadBytesPerFrame"/>) goes a band of rows
	/// a frame: no frame uploads more than the share, the texture still reaches its finest mip, and every mip is the file's.
	/// </summary>
	[TestMethod]
	public void AMipLargerThanTheFramesShareGoesInBands()
	{
		var content = ContentFiles.FindGame();
		var path = StreamingTextures( 1 )[0];
		var full = TextureFile.Read( content.TryRead( path ) );
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		var share = full.MipBytes( 0 ) / 4;
		backend.Streamer.UploadBytesPerFrame = share;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

		long most = 0;
		int frames = 0;
		for ( int frame = 0; frame < 400 && stream.ResidentTop > 0; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			most = Math.Max( most, backend.Streamer.Uploaded );
			if ( backend.Streamer.Uploaded > 0 ) frames++;
			Thread.Sleep( 2 );
		}

		Assert.AreEqual( 0, stream.ResidentTop, "it gets there" );
		Assert.IsTrue( most <= share, $"a frame uploaded {most} bytes of a {share}-byte share" );
		Assert.IsTrue( frames >= 4, $"its top mip took {frames} frames" );
		SettleImage( backend, texture, texture.Width );
		for ( int mip = 0; mip < full.Mips; mip++ ) Assert.IsTrue( ReadMip( texture.Handle, mip ).AsSpan().SequenceEqual( full.Mip( mip ) ), $"mip {mip}" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A streamed texture nothing asks for gives its mips back down to its tail after <see cref="TextureStreamer.IdleSeconds"/>,
	/// with room to spare: what a map streamed in doesn't stay resident once the map has gone.
	/// </summary>
	[TestMethod]
	public void UnaskedTexturesGoBackToTheirTail()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		backend.Streamer.WindowFrames = int.MaxValue;
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

		for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop );

		// No longer asked for, with no budget: kept while it's been idle less than the idle time, then back to the tail
		backend.Streamer.IdleSeconds = 0.5;
		for ( int frame = 0; frame < 20; frame++ )
		{
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop, "not idle long enough yet" );
		for ( int frame = 0; frame < 400 && stream.ResidentTop < stream.TailTop; frame++ )
		{
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( stream.TailTop, stream.ResidentTop );

		// Swapped in at the next frame: waiting for others to join it, the asks of the last window would grow it again
		// first (this test's idle time is far shorter than a game's), and that image would take the tail's place
		var replaceAfter = Device.ReplaceAfterFrames;
		Device.ReplaceAfterFrames = 0;
		try
		{
			SettleImage( backend, texture, Math.Max( texture.Width >> stream.TailTop, 1 ) );
		}
		finally
		{
			Device.ReplaceAfterFrames = replaceAfter;
		}

		Assert.AreEqual( Math.Max( texture.Width >> stream.TailTop, 1 ), Device.InfoOf( texture.Handle ).Width );
		Assert.AreEqual( 0, backend.Streamer.Waiting, "an expired ask doesn't stream the texture back in" );
		Assert.IsTrue( backend.Streamer.IdleGivenBack > 0 );
		Device.WaitIdle();
	}

	/// <summary>
	/// A streamed texture asked only for coarser mips than it holds for <see cref="TextureStreamer.IdleSeconds"/> gives the
	/// finer ones back, down to what's asked: textures something came close to kept their finest mips for good, ~90 MiB on
	/// Construct at Low. One still asked for its finest keeps them.
	/// </summary>
	[TestMethod]
	public void TexturesAskedForLessGiveTheirFinerMipsBack()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		backend.Streamer.WindowFrames = int.MaxValue;
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

		for ( int frame = 0; frame < 200 && stream.ResidentTop > 0; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop );
		var small = Math.Max( texture.Width >> 2, 1 );
		var top = stream.TopFor( small );
		if ( top == 0 || top > stream.TailTop ) Assert.Inconclusive( "the texture has too few mips" );

		// Asked for its finest all along: kept
		backend.Streamer.WindowFrames = 4;
		backend.Streamer.IdleSeconds = 0.5;
		for ( int frame = 0; frame < 150; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop, "asked for its finest mips: kept" );
		Assert.AreEqual( 0, backend.Streamer.FinerGivenBack );

		// Asked for a quarter of its side: once that's all it's been asked for for the idle time, down to it, and no further
		for ( int frame = 0; frame < 400 && stream.ResidentTop < top; frame++ )
		{
			backend.AskTextures( material, small );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( top, stream.ResidentTop );
		Assert.IsTrue( backend.Streamer.FinerGivenBack > 0 );
		for ( int frame = 0; frame < 50; frame++ )
		{
			backend.AskTextures( material, small );
			backend.BeginFrame();
		}

		Assert.AreEqual( top, stream.ResidentTop, "kept at what's asked" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A disposed streamed texture is forgotten at the next frame's start, and frames with nothing of the device's disposed
	/// don't walk the streamed textures looking for disposed ones.
	/// </summary>
	[TestMethod]
	public void DisposedTexturesAreForgottenWithoutLookingEveryFrame()
	{
		var paths = StreamingTextures( 2 );
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var kept = (BackendTexture)backend.MaterialTextureFile( paths[0] );
		var gone = (BackendTexture)backend.MaterialTextureFile( paths[1] );
		backend.BeginFrame();
		Assert.AreEqual( 2, backend.Streamer.Count );

		var scans = backend.Streamer.ForgetScans;
		for ( int frame = 0; frame < 10; frame++ ) backend.BeginFrame();
		Assert.AreEqual( scans, backend.Streamer.ForgetScans, "looked for disposed textures with none disposed" );

		gone.Dispose();
		backend.BeginFrame();
		Assert.AreEqual( 1, backend.Streamer.Count );
		Assert.AreEqual( scans + 1, backend.Streamer.ForgetScans );
		Assert.IsTrue( kept.IsValid );
		Device.WaitIdle();
	}

	/// <summary>
	/// One texture asked for on its own (the engine's <c>Texture.MarkUsed</c> with a size) grows to the mip that covers the
	/// size and no finer, as a draw of its material asking for that size would.
	/// </summary>
	[TestMethod]
	public void TextureAskedAloneGrowsToTheMipCoveringTheSize()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		var size = stream.MaxSide / 2;
		var wanted = stream.TopFor( size );
		Assert.IsTrue( wanted < stream.TailTop, "the size needs more than the tail" );

		for ( int frame = 0; frame < 200 && stream.ResidentTop > wanted; frame++ )
		{
			backend.AskTexture( texture, size );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( wanted, stream.ResidentTop );
		Device.WaitIdle();
	}

	/// <summary>A draw asking for a size wants the coarsest mip at least that large, and its tail for nothing.</summary>
	[TestMethod]
	public void AskedSizeWantsTheCoarsestMipThatCoversIt()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var stream = ((BackendTexture)backend.MaterialTextureFile( path )).Stream;

		Assert.AreEqual( 0, stream.TopFor( TextureSizes.All ) );
		Assert.AreEqual( 0, stream.TopFor( stream.MaxSide ) );
		Assert.AreEqual( 1, stream.TopFor( stream.MaxSide / 2 ) );
		Assert.AreEqual( 0, stream.TopFor( stream.MaxSide / 2 + 1 ) );
		Assert.AreEqual( stream.TailTop, stream.TopFor( 0 ) );
		Assert.AreEqual( stream.TailTop, stream.TopFor( 1 ) );
	}

	/// <summary>
	/// Video memory full: a build whose image can't be made is dropped and the texture keeps the mips it has, nothing throws,
	/// and once there's room again it grows. A capped budget (<see cref="Device.MemoryBudgetLimit"/>) makes it give mips back
	/// down to its tail.
	/// </summary>
	[TestMethod]
	public void FullVideoMemoryKeepsFewerMips()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );

		void Ask( int frames, Func<bool> until )
		{
			for ( int frame = 0; frame < frames && !until(); frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}
		}

		try
		{
			Device.Allocator.RefuseDeviceLocal = true;
			Device.Allocator.SystemFallback = false;
			Ask( 100, () => backend.Streamer.OutOfMemoryBuilds > 0 );
			Assert.IsTrue( backend.Streamer.OutOfMemoryBuilds > 0, "a build ran out of memory" );
			Assert.AreEqual( stream.TailTop, stream.ResidentTop, "and the texture kept its tail" );
			Assert.IsTrue( texture.IsValid );
		}
		finally
		{
			Device.Allocator.RefuseDeviceLocal = false;
			Device.Allocator.SystemFallback = true;
		}

		Ask( 400, () => stream.ResidentTop == 0 );
		Assert.AreEqual( 0, stream.ResidentTop, "with room again it grows" );

		try
		{
			Device.MemoryBudgetLimit = 1;
			Ask( 400, () => stream.ResidentTop == stream.TailTop );
			Assert.AreEqual( stream.TailTop, stream.ResidentTop, "a capped budget gives mips back" );
		}
		finally
		{
			Device.MemoryBudgetLimit = 0;
		}

		Device.WaitIdle();
	}

	/// <summary>
	/// The texture quality's largest side (<see cref="BackendDevice.TextureMaxSide"/>): asked for every mip, a texture grows only
	/// to the first mip that fits it; a smaller one gives the finer mips back, and none lets it grow to every mip.
	/// </summary>
	[TestMethod]
	public void LargestSideCapsStreamedMips()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
		if ( stream.TailTop < 2 ) Assert.Inconclusive( "The texture has too few mips above its tail." );

		void Ask( int frames, Func<bool> until )
		{
			for ( int frame = 0; frame < frames && !until(); frame++ )
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}
		}

		backend.TextureMaxSide = stream.MaxSide >> 1;
		Ask( 400, () => stream.ResidentTop == 1 );
		Ask( 20, () => false );
		Assert.AreEqual( 1, stream.ResidentTop, "grows to the cap and no further" );

		backend.TextureMaxSide = stream.MaxSide >> 2;
		Ask( 400, () => stream.ResidentTop == 2 );
		Assert.AreEqual( 2, stream.ResidentTop, "a smaller cap gives the finer mips back" );
		Assert.IsTrue( backend.Streamer.CappedBack > 0, "counted" );

		backend.TextureMaxSide = 0;
		Ask( 400, () => stream.ResidentTop == 0 );
		Assert.AreEqual( 0, stream.ResidentTop, "no cap, every mip" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A build begun before the largest side shrank, finer than it allows now, is dropped whether the cap changed during its
	/// read or after it had uploaded some of its mips: the texture keeps the image it had, never swapping in the finer one.
	/// </summary>
	[TestMethod]
	public void BuildsFinerThanANewCapAreDropped()
	{
		var path = StreamingTextures( 1 )[0];
		foreach ( var partly in new[] { false, true } )
		{
			using var backend = new BackendDevice( Device ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
			if ( stream.TailTop < 2 ) Assert.Inconclusive( "The texture has too few mips above its tail." );
			var capped = stream.MaxSide >> 2;
			var finest = 2;

			void Frame()
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Assert.IsTrue( stream.ResidentTop >= finest, $"partly {partly}: never finer than mip {finest}, holds {stream.ResidentTop}" );
			}

			// Capped, it grows to a usable image of mip 2 on
			backend.TextureMaxSide = capped;
			for ( int frame = 0; frame < 400 && stream.ResidentTop != 2; frame++ ) { Frame(); Thread.Sleep( 5 ); }
			for ( int frame = 0; frame < 400 && stream.Building is not null; frame++ ) { Frame(); Thread.Sleep( 5 ); }
			Assert.AreEqual( 2, stream.ResidentTop, $"partly {partly}" );
			var width = Math.Max( texture.Width >> 2, 1 );
			SettleImage( backend, texture, width );
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, $"partly {partly}: the live image is mip 2's before the cap lifts" );

			// The cap lifted: a build of every mip starts, and the cap comes back during its read, or after its first upload
			var armed = 0;
			if ( partly ) backend.Streamer.UploadBytesPerFrame = 1;
			else TextureStreamer.ReadForTests = _ => { if ( Interlocked.Exchange( ref armed, 0 ) == 1 ) backend.TextureMaxSide = capped; };
			try
			{
				finest = 0;
				armed = 1;
				backend.TextureMaxSide = 0;
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				var build = stream.Building;
				Assert.IsNotNull( build, $"partly {partly}: a build of finer mips" );
				Assert.AreEqual( 0, build.Top );
				finest = 2;
				if ( partly )
				{
					for ( int i = 0; i < 400 && !build.Read.IsCompleted; i++ ) Thread.Sleep( 5 );
					Frame();
					Assert.AreSame( build, stream.Building, "partly uploaded, not swapped in yet" );
					Assert.IsTrue( build.NextMip >= build.Top && build.NextMip < build.Texture.Mips - 1, $"some mips written: next {build.NextMip}" );
					backend.TextureMaxSide = capped;
				}

				for ( int frame = 0; frame < 100 && stream.Building is not null; frame++ ) { Frame(); Thread.Sleep( 5 ); }
				Assert.IsNull( stream.Building, $"partly {partly}: dropped" );
				for ( int frame = 0; frame < 20; frame++ ) Frame();
				Assert.AreEqual( 2, stream.ResidentTop, $"partly {partly}: the image it had" );
				Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, $"partly {partly}: its image is still mip 2's" );
				Assert.IsTrue( texture.IsValid );
			}
			finally
			{
				TextureStreamer.ReadForTests = null;
			}

			Device.WaitIdle();
		}
	}

	/// <summary>
	/// One admission pass over two textures that want every mip (<see cref="TextureStreamer.AdmitGrowth"/>): the first takes
	/// its growth from both rooms, the whole new image from video memory's and what it adds from the texture budget's, and the
	/// second gets the finest mip what's left affords. With video memory the limit, charging the first only what it adds would
	/// leave the second a finer mip; with the budget the limit, charging it its whole image would leave the second a coarser one.
	/// </summary>
	[TestMethod]
	public void OneAdmissionPassChargesTheFirstGrowthToBothRooms()
	{
		var paths = StreamingTextures( 2 );
		if ( paths.Count < 2 ) Assert.Inconclusive( "Two streaming textures are needed." );
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var a = ((BackendTexture)backend.MaterialTextureFile( paths[0] )).Stream;
		var b = ((BackendTexture)backend.MaterialTextureFile( paths[1] )).Stream;
		if ( b.TailTop < 2 || a.TailTop < 1 ) Assert.Inconclusive( $"The textures have too few mips above their tails ({a.TailTop}, {b.TailTop})." );
		a.Asked = a.AskedBefore = b.Asked = b.AskedBefore = 0;
		const long Unlimited = long.MaxValue / 4;
		var candidates = new List<StreamedTexture> { a, b };

		// The second's mip, -1 when it can't grow at all
		int Second( long videoGrow, long budgetGrow, out long videoLeft, out long budgetLeft )
		{
			var admitted = new List<(StreamedTexture Texture, int Top, long Bytes)>();
			long ahead = 0;
			TextureStreamer.AdmitGrowth( candidates, ref videoGrow, ref budgetGrow, 0, 8, ref ahead, Unlimited, admitted );
			Assert.AreSame( a, admitted[0].Texture, "the first admitted first" );
			Assert.AreEqual( 0, admitted[0].Top, "and takes every mip" );
			(videoLeft, budgetLeft) = (videoGrow, budgetGrow);
			return admitted.Count > 1 ? admitted[1].Top : -1;
		}

		// Video memory the limit: the first's whole image taken from it leaves the second short of mip 1 by less than the
		// first's resident bytes (charged only what it adds, the second would get mip 1)
		var coarser = b.TailTop > 2 ? 2 : -1;
		var video = a.BytesFrom( 0 ) + b.BytesFrom( 1 ) - a.ResidentBytes / 2;
		Assert.AreEqual( coarser, Second( video, Unlimited, out var videoLeft, out _ ), "video memory the limit: the second short of mip 1" );
		Assert.AreEqual( video - a.BytesFrom( 0 ) - (coarser < 0 ? 0 : b.BytesFrom( 2 )), videoLeft, "each charged its whole image" );

		// The budget the limit: the first charged what it adds leaves the second mip 1, by less than the first's resident bytes
		// (charged its whole image, the second would be short of it)
		var budget = (a.BytesFrom( 0 ) - a.ResidentBytes) + (b.BytesFrom( 1 ) - b.ResidentBytes) + a.ResidentBytes / 2;
		Assert.AreEqual( 1, Second( Unlimited, budget, out _, out var budgetLeft ), "the budget the limit: the second gets mip 1" );
		Assert.AreEqual( a.ResidentBytes / 2, budgetLeft, "each charged what it adds" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A finer image swapped in but still waiting for a device frame to take it (<see cref="Device.Replace"/>)
	/// when the cap falls below it is taken back: the live image stays the one it had, and so do its mips and the resident bytes.
	/// </summary>
	[TestMethod]
	public void AReplacementWaitingAboveANewCapIsTakenBack()
	{
		var path = StreamingTextures( 1 )[0];
		var after = Device.ReplaceAfterFrames;
		try
		{
			using var backend = new BackendDevice( Device ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
			if ( stream.TailTop < 2 ) Assert.Inconclusive( "The texture has too few mips above its tail." );
			var capped = stream.MaxSide >> 2;

			void Frame()
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			// Capped, it holds mip 2 on, in its live image
			backend.TextureMaxSide = capped;
			for ( int frame = 0; frame < 400 && (stream.ResidentTop != 2 || stream.Building is not null); frame++ ) Frame();
			var width = Math.Max( texture.Width >> 2, 1 );
			SettleImage( backend, texture, width );
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, "the live image is mip 2's" );

			// The cap lifted: every mip built and swapped in, waiting for its device frame
			Device.ReplaceAfterFrames = 100000;
			backend.TextureMaxSide = 0;
			for ( int frame = 0; frame < 400 && !Device.IsReplacing( texture.Handle ); frame++ ) Frame();
			Assert.IsTrue( Device.IsReplacing( texture.Handle ), "the finer image waits to be swapped in" );
			Assert.AreEqual( 0, stream.ResidentTop );

			// The cap back before it's swapped in, and the swap made due at once
			backend.TextureMaxSide = capped;
			Device.ReplaceSoon();
			Frame();
			Device.ReplaceSoon();
			Frame();
			Assert.IsFalse( Device.IsReplacing( texture.Handle ), "taken back" );
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, "the live image is still mip 2's" );
			Assert.AreEqual( 2, stream.ResidentTop, "and its mips" );
			Assert.AreEqual( stream.BytesFrom( 2 ), stream.ResidentBytes );
			Assert.AreEqual( stream.ResidentBytes, backend.Streamer.ResidentBytes, "the resident bytes as they were" );
			Assert.IsTrue( backend.Streamer.CappedWithdrawn > 0 );
			for ( int frame = 0; frame < 20; frame++ ) Frame();
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, "nothing finer later" );
			Device.WaitIdle();
		}
		finally
		{
			Device.ReplaceAfterFrames = after;
		}
	}

	/// <summary>
	/// A copy of a texture's live image waiting to be swapped in (as moving it out of a draining block queues one) after its
	/// growth was swapped in isn't taken for that growth when the cap falls: the texture gives its mips back from what it holds,
	/// and its live image and resident bytes end at the cap.
	/// </summary>
	[TestMethod]
	public void ACopyWaitingAfterAGrowthIsntTakenBackForIt()
	{
		var path = StreamingTextures( 1 )[0];
		var after = Device.ReplaceAfterFrames;
		try
		{
			using var backend = new BackendDevice( Device ) { StreamTextures = true };
			var texture = (BackendTexture)backend.MaterialTextureFile( path );
			var stream = texture.Stream;
			using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
			if ( stream.TailTop < 2 ) Assert.Inconclusive( "The texture has too few mips above its tail." );
			var capped = stream.MaxSide >> 2;

			void Frame()
			{
				backend.AskTextures( material, TextureSizes.All );
				backend.BeginFrame();
				Thread.Sleep( 5 );
			}

			// Mip 2 on, live; then every mip, swapped in at once
			backend.TextureMaxSide = capped;
			for ( int frame = 0; frame < 400 && (stream.ResidentTop != 2 || stream.Building is not null); frame++ ) Frame();
			SettleImage( backend, texture, Math.Max( texture.Width >> 2, 1 ) );
			Device.ReplaceAfterFrames = 0;
			backend.TextureMaxSide = 0;
			for ( int frame = 0; frame < 400 && Device.InfoOf( texture.Handle ).Width != texture.Width; frame++ ) Frame();
			Assert.AreEqual( texture.Width, Device.InfoOf( texture.Handle ).Width, "every mip live" );

			// A copy of the live image waiting, then the cap back
			Device.ReplaceAfterFrames = 100000;
			// Relocate can decline a move when no existing block has space. Make the copy
			// explicitly so the pending swap is tested with dedicated images too.
			var info = Device.InfoOf( texture.Handle );
			var copy = Device.CreateTexture( info );
			Assert.IsTrue( copy.IsValid );
			Device.CopyMips( texture.Handle, texture.Layout, 0, copy, 0, info.Mips );
			texture.Swap( copy );
			Assert.IsTrue( Device.IsReplacing( texture.Handle ) );
			backend.TextureMaxSide = capped;
			Frame();
			Device.ReplaceAfterFrames = 0;
			var width = Math.Max( texture.Width >> 2, 1 );
			for ( int frame = 0; frame < 400 && (stream.ResidentTop != 2 || stream.Building is not null || Device.IsReplacing( texture.Handle ) || Device.InfoOf( texture.Handle ).Width != width); frame++ ) Frame();
			Assert.AreEqual( 2, stream.ResidentTop, "given back to the cap" );
			Assert.AreEqual( width, Device.InfoOf( texture.Handle ).Width, "its live image too" );
			Assert.AreEqual( stream.BytesFrom( 2 ), stream.ResidentBytes );
			Assert.AreEqual( stream.ResidentBytes, backend.Streamer.ResidentBytes, "and the resident bytes" );
			Device.WaitIdle();
		}
		finally
		{
			Device.ReplaceAfterFrames = after;
		}
	}

	/// <summary>
	/// Short of the texture budget for every mip, a texture grows to the finest mip the budget affords rather than staying
	/// where it is.
	/// </summary>
	[TestMethod]
	public void ATextureGrowsToTheFinestMipTheBudgetAffords()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
		if ( stream.TailTop < 2 ) Assert.Inconclusive( "The texture has too few mips above its tail." );

		// The budget keeps a tenth back: this one affords every mip from 1 on, not mip 0
		var budget = (long)((stream.BytesFrom( 1 ) / 0.9 + stream.BytesFrom( 0 ) / 0.9) / 2);
		backend.TextureBudgetBytes = budget;
		for ( int frame = 0; frame < 400 && stream.ResidentTop != 1; frame++ )
		{
			backend.AskTextures( material, TextureSizes.All );
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 1, stream.ResidentTop, "the finest mip the budget affords" );
		Assert.IsTrue( backend.Streamer.ResidentBytes <= budget, "within it" );
		Device.WaitIdle();
	}

	/// <summary>
	/// The streamer only looks again at textures that may have come to want more mips (asked for finer, built, added,
	/// pinned), not at every texture each frame: one that settled at its tail with nothing asking grows once it's pinned,
	/// with no ask.
	/// </summary>
	[TestMethod]
	public void SettledTextureGrowsWhenPinned()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;

		for ( int frame = 0; frame < 20; frame++ ) backend.BeginFrame();
		if ( stream.ResidentTop == 0 ) Assert.Inconclusive( "The texture started with every mip." );

		stream.Pinned = true;
		for ( int frame = 0; frame < 400 && stream.ResidentTop != 0; frame++ )
		{
			backend.BeginFrame();
			Thread.Sleep( 5 );
		}

		Assert.AreEqual( 0, stream.ResidentTop, "pinned, it grows to every mip" );
		Device.WaitIdle();
	}

	/// <summary>
	/// A streamed texture in a block being emptied (defragmenting) is copied into new memory on the GPU between frames and
	/// swapped in under its handle: an image elsewhere, with every mip, its materials' versions as they were.
	/// </summary>
	[TestMethod]
	public void TexturesMoveOutOfDrainingBlocks()
	{
		var path = StreamingTextures( 1 )[0];
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		var texture = (BackendTexture)backend.MaterialTextureFile( path );
		var stream = texture.Stream;
		using var material = new BackendMaterial( "streamed", null, null, new( StringComparer.OrdinalIgnoreCase ) { ["g_tColor"] = texture } );
		backend.BeginFrame();

		var before = texture.Handle;
		var block = Device.Get( before ).Memory.Block;
		var version = material.Version;
		Device.Allocator.Drain( block );

		// Room in another block of its kind that's in use (a move never fills an empty block)
		var room = Device.CreateTexture( new TextureInfo { Width = 256, Height = 256, Format = Format.RGBA8Unorm, Usage = TextureUsage.Sampled | TextureUsage.CopyDestination, Name = "Room", Content = true } );
		try
		{
			for ( int frame = 0; frame < 20 && Device.Get( texture.Handle ).Memory.Block == block; frame++ ) backend.BeginFrame();
		}
		finally
		{
			Device.Allocator.Undrain( block );
			Device.Destroy( room );
		}

		Assert.AreEqual( before, texture.Handle, "the handle stays" );
		Assert.AreNotSame( block, Device.Get( texture.Handle ).Memory.Block, "moved into another block" );
		Assert.AreEqual( stream.TailTop, stream.ResidentTop );
		Assert.AreEqual( version, material.Version, "its materials aren't made again" );
		Assert.IsTrue( backend.Streamer.Moved >= 1 );
		Device.WaitIdle();
	}
	/// <summary>
	/// Kept images destroyed since they were kept are forgotten while a block drains, shortening the list the pass is going
	/// through: the pass stops at its new end. It went past it, out of range, every frame a lightmap bake made and freed
	/// textures while blocks drained.
	/// </summary>
	[TestMethod]
	public void DestroyedKeptImagesAreForgottenWhileBlocksDrain()
	{
		using var backend = new BackendDevice( Device ) { StreamTextures = true };
		backend.BeginFrame();
		var images = new TextureHandle[3];
		for ( int i = 0; i < images.Length; i++ )
		{
			images[i] = Device.CreateTexture( new TextureInfo { Width = 64, Height = 64, Format = Format.RGBA8Unorm, Usage = TextureUsage.Sampled | TextureUsage.CopyDestination, Name = $"Kept {i}", Content = true } );
			backend.Streamer.Keep( images[i] );
		}

		backend.BeginFrame();
		Device.Destroy( images[0] );
		Device.Destroy( images[1] );
		var block = Device.Get( images[2] ).Memory.Block;
		Device.Allocator.Drain( block );
		try
		{
			// Enough passes to reach the kept images past whatever else the streamer keeps
			for ( int frame = 0; frame < 200; frame++ ) backend.BeginFrame();
		}
		finally
		{
			Device.Allocator.Undrain( block );
		}

		Device.Destroy( images[2] );
		Device.WaitIdle();
	}

	/// <summary>
	/// A big whole texture read ahead (<see cref="BackendDevice.LoadTextureAsync"/>, as a map's lightmaps are) has its mips
	/// staged in an upload buffer by the worker that read it, so the frame that makes it only records copies; the texture
	/// holds the file's mips. Before, the frame copied them into upload memory, and a mip over an upload page took an upload
	/// allocation of its own (Construct's lightmaps: 96 ms of a frame).
	/// </summary>
	[TestMethod]
	public void BigTextureReadAheadIsMadeFromStagedMips()
	{
		var root = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( root is null ) Missing.Content( "No game content" );

		string path = null;
		TextureFile file = null;
		foreach ( var candidate in Directory.EnumerateFiles( Path.Combine( root, "materials" ), "*.vtex_c", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
		{
			if ( new FileInfo( candidate ).Length < 1 << 20 ) continue;
			var read = TextureFile.Load( candidate );
			if ( read.Dimension == TextureDimension.Texture3D || read.Format == Format.Unknown || read.TopMip != 0 || TextureStreamer.Bytes( read, 0 ) < 1 << 20 ) continue;
			path = Path.GetRelativePath( root, candidate ).Replace( '\\', '/' )[..^2];
			file = read;
			break;
		}

		if ( path is null ) Missing.Content( "No texture of 1 MiB or more (not a volume) in the core content" );

		var stageAhead = BackendDevice.StageAheadBytes;
		BackendDevice.StageAheadBytes = 1 << 20;
		try
		{
			using var backend = new BackendDevice( Device );
			GpuTexture texture = null;
			for ( int i = 0; i < 500 && texture is null; i++ )
			{
				// A frame each try: what it makes is within each frame's budget
				backend.BeginFrame();
				texture = backend.LoadTextureAsync( path, out var pending );
				if ( texture is null && !pending ) break;
				if ( texture is null ) Thread.Sleep( 10 );
			}

			Assert.IsNotNull( texture, path );
			Assert.AreEqual( 1, backend.StagedTextures, $"{path} is made from staged mips" );

			Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "After the staged copies" ) ) );
			var (handle, layout) = BackendDevice.Unwrap( texture );
			var pixels = ReadBack( handle, layout );
			var expected = file.Mip( 0 )[..(file.MipBytes( 0 ) / file.Slices)];
			CollectionAssert.AreEqual( expected.ToArray(), pixels[..expected.Length], $"{path}: mip 0 as the file has it" );
		}
		finally
		{
			BackendDevice.StageAheadBytes = stageAhead;
		}

		Assert.AreEqual( 0, TakeValidationErrors().Length, "validation errors" );
		Device.WaitIdle();
	}
}
