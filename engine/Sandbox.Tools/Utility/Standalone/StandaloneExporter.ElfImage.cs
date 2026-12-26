using System;
using System.Buffers.Binary;
using System.IO;

namespace Editor;

partial class StandaloneExporter
{
	/// <summary>
	/// Makes an x86-64 glibc executable start on any glibc distribution, the Steam Linux Runtime included. An apphost made
	/// by a distribution's or Homebrew's .NET SDK asks for that SDK's loader and library folders, which the machines a
	/// game is played on don't have. Other architectures and C libraries, such as musl, aren't supported.
	/// </summary>
	internal static class ElfImage
	{
		/// <summary>Where the x86-64 ABI puts glibc's loader.</summary>
		public const string Interpreter = "/lib64/ld-linux-x86-64.so.2";

		private const int HeaderSize = 64;
		private const int ProgramHeaderSize = 56;
		private const ushort MachineX64 = 62;
		private const uint ProgramInterpreter = 3;
		private const uint ProgramDynamic = 2;
		private const long DynamicNull = 0;
		private const long DynamicRPath = 15;
		private const long DynamicDebug = 21;
		private const long DynamicRunPath = 29;

		/// <summary>
		/// Point <paramref name="image"/> at the standard loader and drop its library search paths, in place.
		/// Throws <see cref="InvalidDataException"/>, changing nothing, if it isn't an executable this can do that to.
		/// </summary>
		public static void MakePortable( byte[] image )
		{
			if ( image is not [0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, ..] || image.Length < HeaderSize )
				throw new InvalidDataException( "Not a 64-bit little endian ELF image" );

			if ( BinaryPrimitives.ReadUInt16LittleEndian( image.AsSpan( 18 ) ) != MachineX64 )
				throw new InvalidDataException( "Not an x86-64 executable" );

			var headers = BinaryPrimitives.ReadUInt64LittleEndian( image.AsSpan( 32 ) );
			var size = BinaryPrimitives.ReadUInt16LittleEndian( image.AsSpan( 54 ) );
			var count = BinaryPrimitives.ReadUInt16LittleEndian( image.AsSpan( 56 ) );

			bool Inside( ulong offset, ulong length ) => offset <= (ulong)image.Length && length <= (ulong)image.Length - offset;

			if ( size != ProgramHeaderSize || !Inside( headers, (ulong)count * size ) )
				throw new InvalidDataException( "The executable's program headers are invalid" );

			// Every header is checked before anything is written
			var hasInterpreter = false;
			for ( int i = 0; i < count; i++ )
			{
				var header = image.AsSpan( (int)headers + i * size, size );
				var length = BinaryPrimitives.ReadUInt64LittleEndian( header[32..] );
				if ( !Inside( BinaryPrimitives.ReadUInt64LittleEndian( header[8..] ), length ) )
					throw new InvalidDataException( "A segment of the executable lies outside it" );

				if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != ProgramInterpreter )
					continue;

				if ( length < (ulong)Interpreter.Length + 1 )
					throw new InvalidDataException( $"No room in the executable to name {Interpreter}" );

				hasInterpreter = true;
			}

			if ( !hasInterpreter )
				throw new InvalidDataException( "The executable names no loader, so it isn't a dynamically linked apphost" );

			for ( int i = 0; i < count; i++ )
			{
				var header = image.AsSpan( (int)headers + i * size, size );
				var type = BinaryPrimitives.ReadUInt32LittleEndian( header );
				var offset = (int)BinaryPrimitives.ReadInt64LittleEndian( header[8..] );
				var length = (int)BinaryPrimitives.ReadInt64LittleEndian( header[32..] );

				if ( type == ProgramInterpreter )
				{
					var interpreter = image.AsSpan( offset, length );
					interpreter.Clear();
					System.Text.Encoding.ASCII.GetBytes( Interpreter, interpreter );
					BinaryPrimitives.WriteInt64LittleEndian( header[32..], Interpreter.Length + 1 ); // p_filesz
					BinaryPrimitives.WriteInt64LittleEndian( header[40..], Interpreter.Length + 1 ); // p_memsz
				}
				else if ( type == ProgramDynamic )
				{
					for ( int at = offset; at + 16 <= offset + length; at += 16 )
					{
						var tag = BinaryPrimitives.ReadInt64LittleEndian( image.AsSpan( at ) );
						if ( tag == DynamicNull ) break;
						if ( tag != DynamicRPath && tag != DynamicRunPath ) continue;

						// An entry can't be removed without moving the rest, and this one does nothing to a game
						BinaryPrimitives.WriteInt64LittleEndian( image.AsSpan( at ), DynamicDebug );
						BinaryPrimitives.WriteInt64LittleEndian( image.AsSpan( at + 8 ), 0 );
					}
				}
			}
		}
	}
}
