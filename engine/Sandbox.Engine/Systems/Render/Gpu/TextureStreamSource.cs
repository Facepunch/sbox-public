using Borealis.Backend;
using Borealis.Content;
using Borealis.Vulkan;
using Borealis.Source2.Materials;
using System.IO;
using System.Runtime.CompilerServices;

namespace Sandbox;

/// <summary>A prepared tail and its reloadable source, shared by copies made before or after the first draw.</summary>
internal sealed class TextureStreamSource
{
	readonly ContentFiles Files;
	readonly string Path;
	readonly TextureFile tail;
	internal TextureFile Tail => tail;
	readonly Func<int, int, TextureFile> reader;
	volatile TextureMipSource runtime;

	TextureStreamSource( ContentFiles files, string path, TextureFile tail, TextureMipSource source = null )
	{
		Files = files;
		Path = path;
		this.tail = tail;
		runtime = source;
		if ( source is not null ) reader = Read;
	}

	internal BackendTexture Create( BackendDevice device, CommandList list ) => device.CreateTexture( tail, Path, Files, reader, list );

	internal static void Initialize( Texture texture, TextureMipSource source )
	{
		if ( RenderBackend.Default is BorealisVulkanRenderBackend device )
		{
			var format = BorealisVulkanRenderBackend.UploadFormatOf( source.Format );
			if ( format == Format.Unknown || (format.IsCompressed() && !device.CanSample( format )) )
				throw new NotSupportedException( $"Cannot sample texture source format {source.Format} on this device." );

			int top = source.Mips - 1;
			while ( top > 0 && source.Bytes( top - 1, source.Mips ) <= TextureFile.TailBytes ) top--;
			if ( device.Services.StreamTextures && top > 0 )
			{
				// Finish runs on the loader. Share the immutable initial tail with copies and
				// evictions so creating a backing never calls a mount while recording a draw.
				var tail = TextureFile.FromMips( source.Width, source.Height, source.Mips, format, top, top, source.Mips, source.Read( top ) );
				var stream = new TextureStreamSource( null, texture.SourceName ?? "runtime", tail, source );
				// An in-flight read keeps its local callback alive. Unloading severs the reference
				// for subsequent reads, including those of copies retained by other resources.
				Mounting.ResourceLoader.CurrentLifetime.Value?.Register( stream, stream.Close );
				sources.Add( texture, stream );
				return;
			}
		}

		// Small, headless or streaming disabled. The regular path owns the bytes and
		// can forget them after upload, without retaining the callback.
		texture.InitialPixels = source.Read( 0 );
	}

	void Close() => runtime = null;

	void ReadInto( int top, int end, Span<byte> data )
	{
		try
		{
			var source = runtime ?? throw new ObjectDisposedException( Path );
			source.Read( top, end, data );
			if ( runtime is null ) throw new ObjectDisposedException( Path );
		}
		catch ( ObjectDisposedException )
		{
			Close();
			throw;
		}
	}

	TextureFile Read( int top, int end )
	{
		if ( top == tail.TopMip && end == tail.Mips ) return tail;
		var source = runtime;
		if ( source is null ) return null;
		var data = ContentBuffers.Rent( source.Bytes( top, end ) );
		try
		{
			ReadInto( top, end, data.Span );
			return TextureFile.FromMips( source.Width, source.Height, source.Mips, tail.Format, tail.TopMip, top, end, data.Array, data );
		}
		catch
		{
			ContentBuffers.Return( data );
			throw;
		}
	}

	internal static void Forget( Texture texture ) => sources.Remove( texture );

	static readonly ConditionalWeakTable<Texture, TextureStreamSource> sources = new();

	internal static TextureStreamSource SourceOf( Texture texture ) => sources.TryGetValue( texture, out var source ) ? source : null;

	internal static Texture Load( ContentFiles files, string path )
	{
		if ( RenderBackend.Default is BorealisVulkanRenderBackend { Services.StreamTextures: true } )
		{
			// Small files fit in the first read. Larger ones need only the resource blocks
			// to describe the texture and decide whether it has a streamable mip chain.
			const int prefixSize = 4096;
			if ( files.TryReadPrefix( path, prefixSize ) is not { } prefix ) return null;
			if ( prefix.Length < prefixSize ) return EngineTextureServices.FromVtex( prefix );
			var size = TextureHeader.BytesNeeded( prefix );
			if ( size > prefix.Length )
			{
				prefix = files.TryReadPrefix( path, size );
				if ( prefix is null ) return null;
			}
			if ( TextureFile.CanStream( prefix ) )
			{
				var texture = EngineTextureServices.FromVtex( TextureHeader.Read( prefix ) );
				var needed = TextureFile.PrefixNeeded( prefix, TextureFile.Tail );
				if ( needed > prefix.Length ) prefix = files.TryReadPrefix( path, needed );
				if ( prefix is null || prefix.Length < needed ) return null;
				sources.Add( texture, new TextureStreamSource( files, path, TextureFile.ReadTail( prefix ) ) );
				return texture;
			}
		}

		return files.TryRead( path ) is { } bytes ? EngineTextureServices.FromVtex( bytes ) : null;
	}

	internal static bool Copy( Texture from, Texture to )
	{
		if ( !sources.TryGetValue( from, out var source ) )
		{
			sources.Remove( to );
			return false;
		}

		sources.AddOrUpdate( to, source );
		return true;
	}

	// The GPU will write the skipped levels. Reuse the prepared tail, even if the archive
	// has gone away, and request just the remaining range.
	byte[] Preserve( int first )
	{
		if ( Files is not null )
			return TextureFile.ReadMipChain( Files.TryRead( Path ) ?? throw new FileNotFoundException( Path ), out _ );

		if ( first < tail.TopMip && runtime is null ) throw new ObjectDisposedException( Path );

		var pixels = new byte[checked((int)TextureStreamer.Bytes( tail, 0 ))];
		// A partial write regenerates all uncompressed mips from level zero.
		if ( !tail.Format.IsCompressed() )
		{
			ReadInto( 0, 1, pixels.AsSpan( pixels.Length - tail.MipBytes( 0 ) ) );
			return pixels;
		}

		int offset = 0;
		for ( int level = tail.Mips - 1; level >= tail.TopMip; --level )
		{
			var mip = tail.Mip( level );
			mip.CopyTo( pixels.AsSpan( offset ) );
			offset += mip.Length;
		}
		if ( first < tail.TopMip )
			ReadInto( first, tail.TopMip, pixels.AsSpan( offset, checked((int)TextureStreamer.Bytes( tail, first )) - offset ) );
		return pixels;
	}

	// The task keeps the immutable source alive even if the texture that issued the copy
	// is disposed. A compiled material may have a stream without an engine-side source.
	internal static TextureFile ReadForCopy( TextureStreamSource source, StreamedTexture stream, int first, int end )
	{
		if ( source is { Files: null } )
			return source.Read( first, end ) ?? throw new ObjectDisposedException( source.Path );

		var files = source?.Files ?? stream.Content;
		var path = source?.Path ?? stream.Path;
		string resolved = null;
		var file = TextureStreamer.ReadMips( files, path, first, ref resolved, out _, end )
			?? throw new IOException( $"Could not read level {first} of {path}." );
		try
		{
			if ( file.Mips < end || file.Slices != 1 ) throw new InvalidDataException( $"Incompatible texture {path}." );
			// Finish any lazy decompression before the frame thread sees the result.
			for ( int level = first; level < end; ++level ) _ = file.Mip( level );
			return file;
		}
		catch
		{
			file.Release();
			throw;
		}
	}

	internal static void Detach( Texture texture, int preserveFrom )
	{
		if ( !sources.TryGetValue( texture, out var source ) ) return;
		if ( preserveFrom < texture.Mips )
		{
			try
			{
				texture.InitialPixels = source.Preserve( preserveFrom );
			}
			catch ( ObjectDisposedException e )
			{
				throw new InvalidOperationException( $"Cannot update '{texture.SourceName}' because its source has closed and the untouched pixels are unavailable.", e );
			}
		}
		sources.Remove( texture );
		texture.ContentsVersion++;
		RenderBackend.ReleaseEverywhere( texture );
	}
}
