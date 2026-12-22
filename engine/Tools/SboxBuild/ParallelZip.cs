using Facepunch.Steps;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Hashing;
using System.Linq;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Facepunch;

/// <summary>
/// Writes a zip with parallel compression. ZipArchive deflates one entry at a
/// time, which made zipping the build the slowest part of uploading it. Entries are written
/// in the order they finish, which zip doesn't care about.
/// </summary>
internal static class ParallelZip
{
	const uint LocalHeaderSignature = 0x04034b50;
	const uint CentralHeaderSignature = 0x02014b50;
	const uint EndOfCentralDirectorySignature = 0x06054b50;
	const uint Zip64EndOfCentralDirectorySignature = 0x06064b50;
	const uint Zip64LocatorSignature = 0x07064b50;

	const ushort Zip64ExtraId = 0x0001;
	const ushort Utf8NamesFlag = 0x0800;
	const ushort VersionDefault = 20;
	const ushort VersionZip64 = 45;
	const ushort MethodStore = 0;
	const ushort MethodDeflate = 8;
	const uint DirectoryAttribute = 0x10;

	const int ReadBufferSize = 1024 * 1024;
	const long StoreAbove = 1024L * 1024 * 1024;
	static readonly ZLibCompressionOptions Compression = new() { CompressionLevel = 3 };

	/// <summary>
	/// A file that's been compressed and is waiting to be written. <see cref="Compressed"/> is
	/// null when deflating didn't make it smaller, then the file is stored as is.
	/// </summary>
	record CompressedFile( string EntryPath, string AbsolutePath, uint Crc, long Length, MemoryStream Compressed, DateTime LastWrite );

	record CentralEntry( byte[] Name, ushort Method, uint Crc, long CompressedLength, long Length, long Offset, uint DosTime, uint ExternalAttributes );

	/// <summary>Report complete parts of the append-only archive as soon as another handle can read them.</summary>
	internal static void CreateInParts( string zipPath, IReadOnlyCollection<(string EntryPath, string AbsolutePath)> files,
		IReadOnlyDictionary<string, string> content, int partSize, Action<int, int> ready, int? maxWorkers = null )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( partSize );
		var number = 0;
		long offset = 0;
		void QueueThrough( long end )
		{
			while ( offset < end )
			{
				var length = (int)Math.Min( partSize, end - offset );
				ready( ++number, length );
				offset += length;
			}
		}

		Create( zipPath, files, content: content, maxWorkers: maxWorkers, onEntryWritten: output =>
		{
			if ( output.Position - offset < partSize ) return;
			output.Flush();
			QueueThrough( output.Position / partSize * partSize );
		} );
		// Include the central directory and any final short part only after the archive closes.
		QueueThrough( new FileInfo( zipPath ).Length );
	}

	/// <param name="files">Zip entry path and the file on disk for each entry.</param>
	/// <param name="emptyFolders">Folder entries to add, each ending in a slash.</param>
	/// <param name="content">Expected hashes of generated files, keyed by absolute path.</param>
	/// <param name="onEntryWritten">The archive is append-only. A reader can flush and consume completed ranges while compression continues.</param>
	/// <param name="maxWorkers">Limit compression when sharing the runner with tests.</param>
	internal static void Create( string zipPath, IReadOnlyCollection<(string EntryPath, string AbsolutePath)> files, IEnumerable<string> emptyFolders = null, IReadOnlyDictionary<string, string> content = null, Action<FileStream> onEntryWritten = null, int? maxWorkers = null )
	{
		var workers = Math.Min( maxWorkers ?? Environment.ProcessorCount, Environment.ProcessorCount );
		var central = new List<CentralEntry>( files.Count );

		using var output = new FileStream( zipPath, FileMode.Create, FileAccess.Write, onEntryWritten is null ? FileShare.None : FileShare.Read, ReadBufferSize );

		// Bounded, so finished files can't pile up in memory faster than they're written
		var compressed = Channel.CreateBounded<CompressedFile>( workers );

		// Biggest first, so the slowest files aren't left until the end with one core busy
		var ordered = files.OrderByDescending( x => new FileInfo( x.AbsolutePath ).Length ).ToList();

		var producer = Task.Run( async () =>
		{
			try
			{
				await Parallel.ForEachAsync( ordered, new ParallelOptions { MaxDegreeOfParallelism = workers }, async ( file, token ) =>
				{
					await compressed.Writer.WriteAsync( Compress( file.EntryPath, file.AbsolutePath, content?.GetValueOrDefault( file.AbsolutePath ) ), token );
				} );

				compressed.Writer.Complete();
			}
			catch ( Exception e )
			{
				compressed.Writer.TryComplete( e );
			}
		} );

		try
		{
			foreach ( var file in compressed.Reader.ReadAllAsync().ToBlockingEnumerable() )
			{
				central.Add( WriteFile( output, file, content?.GetValueOrDefault( file.AbsolutePath ) ) );
				onEntryWritten?.Invoke( output );
			}
		}
		finally
		{
			// A failed stored-file read must also release producers waiting on the bounded channel.
			compressed.Writer.TryComplete();
			producer.GetAwaiter().GetResult();
		}

		foreach ( var folder in emptyFolders ?? [] )
		{
			central.Add( WriteFolder( output, folder ) );
		}

		WriteCentralDirectory( output, central );
	}

	static CompressedFile Compress( string entryPath, string absolutePath, string expected )
	{
		var info = new FileInfo( absolutePath );
		var crc = new Crc32();
		long length = 0;

		// Compressed files are held in memory until they're written, which can't go past 2GB.
		// Nothing in the build is near this, but store anything that big rather than fail.
		var compressed = info.Length < StoreAbove ? new MemoryStream() : null;

		using ( var deflate = compressed is null ? null : new DeflateStream( compressed, Compression, leaveOpen: true ) )
			length = ContentManifest.Copy( absolutePath, deflate ?? Stream.Null, expected, crc );

		// Already compressed data gets bigger when deflated, store those
		if ( compressed is not null && compressed.Length >= length )
		{
			compressed.Dispose();
			compressed = null;
		}

		return new CompressedFile( entryPath, absolutePath, crc.GetCurrentHashAsUInt32(), length, compressed, info.LastWriteTime );
	}

	static CentralEntry WriteFile( Stream output, CompressedFile file, string expected )
	{
		var method = file.Compressed is null ? MethodStore : MethodDeflate;
		var compressedLength = file.Compressed?.Length ?? file.Length;

		var entry = new CentralEntry( Encoding.UTF8.GetBytes( file.EntryPath ), method, file.Crc, compressedLength, file.Length,
			output.Position, ToDosTime( file.LastWrite ), 0 );

		WriteLocalHeader( output, entry );

		if ( file.Compressed is not null )
		{
			file.Compressed.Position = 0;
			file.Compressed.CopyTo( output );
			file.Compressed.Dispose();
		}
		else
		{
			// Stored entries read the source twice. Tests may be running between
			// reads, so verify the bytes we wrote match the ZIP header too.
			var crc = new Crc32();
			var written = ContentManifest.Copy( file.AbsolutePath, output, expected, crc );
			if ( written != file.Length || crc.GetCurrentHashAsUInt32() != file.Crc )
				throw new InvalidDataException( $"File changed while packaging: {file.EntryPath}" );
		}

		return entry;
	}

	static CentralEntry WriteFolder( Stream output, string folder )
	{
		var entry = new CentralEntry( Encoding.UTF8.GetBytes( folder ), MethodStore, 0, 0, 0, output.Position, ToDosTime( DateTime.Now ), DirectoryAttribute );
		WriteLocalHeader( output, entry );
		return entry;
	}

	static bool SizesNeedZip64( CentralEntry entry ) => entry.Length >= uint.MaxValue || entry.CompressedLength >= uint.MaxValue;

	static void WriteLocalHeader( Stream output, CentralEntry entry )
	{
		var zip64 = SizesNeedZip64( entry );

		using var header = new MemoryStream();
		Write32( header, LocalHeaderSignature );
		Write16( header, zip64 ? VersionZip64 : VersionDefault );
		Write16( header, Utf8NamesFlag );
		Write16( header, entry.Method );
		Write32( header, entry.DosTime );
		Write32( header, entry.Crc );
		Write32( header, zip64 ? uint.MaxValue : (uint)entry.CompressedLength );
		Write32( header, zip64 ? uint.MaxValue : (uint)entry.Length );
		Write16( header, (ushort)entry.Name.Length );
		Write16( header, (ushort)(zip64 ? 20 : 0) );
		header.Write( entry.Name );

		if ( zip64 )
		{
			Write16( header, Zip64ExtraId );
			Write16( header, 16 );
			Write64( header, entry.Length );
			Write64( header, entry.CompressedLength );
		}

		header.Position = 0;
		header.CopyTo( output );
	}

	static void WriteCentralDirectory( Stream output, List<CentralEntry> entries )
	{
		var start = output.Position;

		foreach ( var entry in entries )
		{
			var sizesZip64 = SizesNeedZip64( entry );
			var offsetZip64 = entry.Offset >= uint.MaxValue;

			// The zip64 extra only holds the fields whose header value overflowed, in this order
			using var extra = new MemoryStream();
			if ( sizesZip64 )
			{
				Write64( extra, entry.Length );
				Write64( extra, entry.CompressedLength );
			}
			if ( offsetZip64 )
			{
				Write64( extra, entry.Offset );
			}

			var version = extra.Length > 0 ? VersionZip64 : VersionDefault;

			using var header = new MemoryStream();
			Write32( header, CentralHeaderSignature );
			Write16( header, version );
			Write16( header, version );
			Write16( header, Utf8NamesFlag );
			Write16( header, entry.Method );
			Write32( header, entry.DosTime );
			Write32( header, entry.Crc );
			Write32( header, sizesZip64 ? uint.MaxValue : (uint)entry.CompressedLength );
			Write32( header, sizesZip64 ? uint.MaxValue : (uint)entry.Length );
			Write16( header, (ushort)entry.Name.Length );
			Write16( header, (ushort)(extra.Length > 0 ? extra.Length + 4 : 0) );
			Write16( header, 0 ); // comment length
			Write16( header, 0 ); // disk number
			Write16( header, 0 ); // internal attributes
			Write32( header, entry.ExternalAttributes );
			Write32( header, offsetZip64 ? uint.MaxValue : (uint)entry.Offset );
			header.Write( entry.Name );

			if ( extra.Length > 0 )
			{
				Write16( header, Zip64ExtraId );
				Write16( header, (ushort)extra.Length );
				extra.Position = 0;
				extra.CopyTo( header );
			}

			header.Position = 0;
			header.CopyTo( output );
		}

		var end = output.Position;
		var size = end - start;
		var needsZip64 = entries.Count >= ushort.MaxValue || start >= uint.MaxValue || size >= uint.MaxValue;

		using var footer = new MemoryStream();

		if ( needsZip64 )
		{
			Write32( footer, Zip64EndOfCentralDirectorySignature );
			Write64( footer, 44 ); // size of the rest of this record
			Write16( footer, VersionZip64 );
			Write16( footer, VersionZip64 );
			Write32( footer, 0 ); // this disk
			Write32( footer, 0 ); // disk with the central directory
			Write64( footer, entries.Count );
			Write64( footer, entries.Count );
			Write64( footer, size );
			Write64( footer, start );

			Write32( footer, Zip64LocatorSignature );
			Write32( footer, 0 ); // disk with the zip64 end record
			Write64( footer, end );
			Write32( footer, 1 ); // total disks
		}

		Write32( footer, EndOfCentralDirectorySignature );
		Write16( footer, 0 ); // this disk
		Write16( footer, 0 ); // disk with the central directory
		Write16( footer, (ushort)Math.Min( entries.Count, ushort.MaxValue ) );
		Write16( footer, (ushort)Math.Min( entries.Count, ushort.MaxValue ) );
		Write32( footer, (uint)Math.Min( size, uint.MaxValue ) );
		Write32( footer, (uint)Math.Min( start, uint.MaxValue ) );
		Write16( footer, 0 ); // comment length

		footer.Position = 0;
		footer.CopyTo( output );
	}

	static uint ToDosTime( DateTime time )
	{
		if ( time.Year < 1980 )
			time = new DateTime( 1980, 1, 1 );

		var date = ((time.Year - 1980) << 9) | (time.Month << 5) | time.Day;
		var clock = (time.Hour << 11) | (time.Minute << 5) | (time.Second / 2);

		return (uint)((date << 16) | clock);
	}

	static void Write16( Stream stream, ushort value )
	{
		Span<byte> bytes = stackalloc byte[2];
		BinaryPrimitives.WriteUInt16LittleEndian( bytes, value );
		stream.Write( bytes );
	}

	static void Write32( Stream stream, uint value )
	{
		Span<byte> bytes = stackalloc byte[4];
		BinaryPrimitives.WriteUInt32LittleEndian( bytes, value );
		stream.Write( bytes );
	}

	static void Write64( Stream stream, long value )
	{
		Span<byte> bytes = stackalloc byte[8];
		BinaryPrimitives.WriteInt64LittleEndian( bytes, value );
		stream.Write( bytes );
	}
}
