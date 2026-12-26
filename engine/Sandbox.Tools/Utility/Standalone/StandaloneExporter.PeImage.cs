using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Editor;

partial class StandaloneExporter
{
	/// <summary>
	/// Adds resources to a 64-bit PE image without Windows: the image's resources and the new ones go into
	/// a resource section appended after the others, which the resource data directory is pointed at.
	/// </summary>
	internal static class PeImage
	{
		/// <summary>
		/// One resource, known by <paramref name="Name"/> or else by <paramref name="Id"/> within its type.
		/// </summary>
		public record Resource( int Type, string Name, int Id, byte[] Data, int Language = 0 );

		private const int SectionHeaderSize = 40;
		private const uint HighBit = 0x80000000;

		// IMAGE_SCN_CNT_INITIALIZED_DATA | IMAGE_SCN_MEM_READ
		private const uint ResourceSectionFlags = 0x40000040;

		private record struct Layout( int Coff, int Optional, int Sections, int SectionCount );

		private static int U16( byte[] image, int at ) => BinaryPrimitives.ReadUInt16LittleEndian( image.AsSpan( at ) );
		private static uint U32( byte[] image, int at ) => BinaryPrimitives.ReadUInt32LittleEndian( image.AsSpan( at ) );
		private static void Put32( byte[] image, int at, uint value ) => BinaryPrimitives.WriteUInt32LittleEndian( image.AsSpan( at ), value );
		private static uint Align( uint value, uint to ) => (value + to - 1) / to * to;

		private static Layout ReadLayout( byte[] image )
		{
			if ( image is not [(byte)'M', (byte)'Z', ..] || image.Length < 0x40 )
				throw new InvalidDataException( "Not a PE image" );

			var pe = (int)U32( image, 0x3C );
			if ( pe < 0 || pe > image.Length - 4 || U32( image, pe ) != 0x00004550 )
				throw new InvalidDataException( "Not a PE image" );

			var coff = pe + 4;
			var optional = coff + 20;
			if ( U16( image, optional ) != 0x20B )
				throw new InvalidDataException( "Only 64-bit PE images are supported" );

			return new( coff, optional, optional + U16( image, coff + 16 ), U16( image, coff + 2 ) );
		}

		/// <summary>
		/// The image with <paramref name="resources"/> added, replacing those of the same type, name or id, and language.
		/// </summary>
		public static byte[] WithResources( byte[] image, IReadOnlyList<Resource> resources )
		{
			var layout = ReadLayout( image );
			var merged = Read( image ).ToDictionary( x => (x.Type, x.Name, x.Id, x.Language) );
			foreach ( var resource in resources )
			{
				merged[(resource.Type, resource.Name, resource.Id, resource.Language)] = resource;
			}

			var sectionAlignment = U32( image, layout.Optional + 32 );
			var fileAlignment = U32( image, layout.Optional + 36 );
			var sectionCount = layout.SectionCount;

			var newHeader = layout.Sections + sectionCount * SectionHeaderSize;
			if ( newHeader + SectionHeaderSize > U32( image, layout.Optional + 60 ) )
				throw new InvalidDataException( "No room in the image's headers for another section" );

			uint address = 0;
			for ( int i = 0; i < sectionCount; i++ )
			{
				var header = layout.Sections + i * SectionHeaderSize;
				address = Math.Max( address, U32( image, header + 12 ) + Math.Max( U32( image, header + 8 ), U32( image, header + 16 ) ) );

				// The old resources stay where they are, unused: don't leave two sections of one name
				if ( image.AsSpan( header, 8 ).SequenceEqual( ".rsrc\0\0\0"u8 ) )
					".rsrc0\0\0"u8.CopyTo( image.AsSpan( header ) );
			}

			address = Align( address, sectionAlignment );
			var section = Serialize( merged.Values, address );
			var raw = Align( (uint)image.Length, fileAlignment );
			var rawSize = Align( (uint)section.Length, fileAlignment );

			var result = new byte[raw + rawSize];
			image.CopyTo( result, 0 );
			section.CopyTo( result, (int)raw );

			".rsrc\0\0\0"u8.CopyTo( result.AsSpan( newHeader ) );
			Put32( result, newHeader + 8, (uint)section.Length );
			Put32( result, newHeader + 12, address );
			Put32( result, newHeader + 16, rawSize );
			Put32( result, newHeader + 20, raw );
			result.AsSpan( newHeader + 24, 12 ).Clear();
			Put32( result, newHeader + 36, ResourceSectionFlags );

			BinaryPrimitives.WriteUInt16LittleEndian( result.AsSpan( layout.Coff + 2 ), (ushort)(sectionCount + 1) );
			Put32( result, layout.Optional + 56, Align( address + (uint)section.Length, sectionAlignment ) ); // SizeOfImage
			Put32( result, layout.Optional + 64, 0 ); // CheckSum, which nothing checks for an executable
			Put32( result, layout.Optional + 112 + 2 * 8, address ); // The resource data directory
			Put32( result, layout.Optional + 112 + 2 * 8 + 4, (uint)section.Length );

			return result;
		}

		/// <summary>
		/// The resources in the image.
		/// </summary>
		public static List<Resource> Read( byte[] image )
		{
			var layout = ReadLayout( image );
			var list = new List<Resource>();
			var rootAddress = U32( image, layout.Optional + 112 + 2 * 8 );
			if ( rootAddress == 0 )
				return list;

			int Offset( uint address )
			{
				for ( int i = 0; i < layout.SectionCount; i++ )
				{
					var header = layout.Sections + i * SectionHeaderSize;
					var start = U32( image, header + 12 );
					if ( address >= start && address < start + U32( image, header + 16 ) )
						return (int)(address - start + U32( image, header + 20 ));
				}

				throw new InvalidDataException( "A resource lies outside the image's sections" );
			}

			var root = Offset( rootAddress );

			IEnumerable<(string Name, int Id, uint Target)> Entries( int directory )
			{
				var count = U16( image, directory + 12 ) + U16( image, directory + 14 );
				for ( int i = 0; i < count; i++ )
				{
					var entry = directory + 16 + i * 8;
					var key = U32( image, entry );
					string name = null;
					if ( (key & HighBit) != 0 )
					{
						var at = root + (int)(key & ~HighBit);
						name = Encoding.Unicode.GetString( image, at + 2, U16( image, at ) * 2 );
					}

					yield return (name, name is null ? (int)key : 0, U32( image, entry + 4 ));
				}
			}

			int Directory( uint target ) => root + (int)(target & ~HighBit);

			foreach ( var type in Entries( root ) )
			{
				foreach ( var item in Entries( Directory( type.Target ) ) )
				{
					foreach ( var language in Entries( Directory( item.Target ) ) )
					{
						var data = root + (int)language.Target;
						var bytes = image.AsSpan( Offset( U32( image, data ) ), (int)U32( image, data + 4 ) ).ToArray();
						list.Add( new( type.Id, item.Name, item.Id, bytes, language.Id ) );
					}
				}
			}

			return list;
		}

		/// <summary>
		/// A resource section at <paramref name="address"/>: the type, name and language directories, then the
		/// names, the data entries and the data.
		/// </summary>
		private static byte[] Serialize( IEnumerable<Resource> resources, uint address )
		{
			// Windows searches each directory: names first, in order, then ids in order
			var types = resources.GroupBy( x => x.Type ).OrderBy( x => x.Key )
				.Select( type => (Type: type.Key, Items: type.GroupBy( x => (x.Name, x.Id) )
					.OrderBy( x => x.Key.Name is null )
					.ThenBy( x => x.Key.Name, StringComparer.OrdinalIgnoreCase )
					.ThenBy( x => x.Key.Id )
					.Select( x => x.OrderBy( r => r.Language ).ToArray() )
					.ToArray()) )
				.ToArray();

			var items = types.SelectMany( x => x.Items ).ToArray();
			var leaves = items.SelectMany( x => x ).ToArray();

			static int Size( int entries ) => 16 + entries * 8;

			var typeOffset = Size( types.Length );
			var itemOffset = typeOffset + types.Sum( x => Size( x.Items.Length ) );
			var nameOffset = itemOffset + items.Sum( x => Size( x.Length ) );
			var entryOffset = (int)Align( (uint)(nameOffset + items.Where( x => x[0].Name is not null ).Sum( x => 2 + x[0].Name.Length * 2 )), 4 );
			var dataOffset = entryOffset + leaves.Length * 16;

			var total = dataOffset + leaves.Sum( x => (int)Align( (uint)x.Data.Length, 8 ) ) + 8;
			var section = new byte[total];

			void Header( int at, int named, int ids )
			{
				BinaryPrimitives.WriteUInt16LittleEndian( section.AsSpan( at + 12 ), (ushort)named );
				BinaryPrimitives.WriteUInt16LittleEndian( section.AsSpan( at + 14 ), (ushort)ids );
			}

			void Entry( int directory, int index, uint key, uint target )
			{
				Put32( section, directory + 16 + index * 8, key );
				Put32( section, directory + 16 + index * 8 + 4, target );
			}

			Header( 0, 0, types.Length );

			var typeAt = typeOffset;
			var itemAt = itemOffset;
			var nameAt = nameOffset;
			var entryAt = entryOffset;
			var dataAt = (int)Align( (uint)dataOffset, 8 );

			for ( int t = 0; t < types.Length; t++ )
			{
				var (type, typeItems) = types[t];
				Entry( 0, t, (uint)type, HighBit | (uint)typeAt );

				var named = typeItems.Count( x => x[0].Name is not null );
				Header( typeAt, named, typeItems.Length - named );

				for ( int i = 0; i < typeItems.Length; i++ )
				{
					var languages = typeItems[i];
					var key = (uint)languages[0].Id;
					if ( languages[0].Name is { } name )
					{
						key = HighBit | (uint)nameAt;
						BinaryPrimitives.WriteUInt16LittleEndian( section.AsSpan( nameAt ), (ushort)name.Length );
						nameAt += 2 + Encoding.Unicode.GetBytes( name, section.AsSpan( nameAt + 2 ) );
					}

					Entry( typeAt, i, key, HighBit | (uint)itemAt );
					Header( itemAt, 0, languages.Length );

					for ( int l = 0; l < languages.Length; l++ )
					{
						var data = languages[l].Data;
						Entry( itemAt, l, (uint)languages[l].Language, (uint)entryAt );

						Put32( section, entryAt, address + (uint)dataAt );
						Put32( section, entryAt + 4, (uint)data.Length );
						data.CopyTo( section, dataAt );

						entryAt += 16;
						dataAt += (int)Align( (uint)data.Length, 8 );
					}

					itemAt += Size( languages.Length );
				}

				typeAt += Size( typeItems.Length );
			}

			return section;
		}
	}
}
