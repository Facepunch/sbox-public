using Sandbox.Diagnostics;

namespace Sandbox;

internal partial class BytePack
{
	/// <summary>
	/// An object[] array. More expensive than a Value array because each type has to write its type
	/// </summary>
	public class ObjectArrayPacker : Packer
	{
		internal override Identifier Header => Identifier.Array;

		public override void Write( ref ByteStream bs, object obj )
		{
			if ( obj is not Array array ) throw new NotSupportedException();
			var et = obj.GetType().GetElementType();

			bs.Write( array.Length );

			if ( et == typeof( object ) )
			{
				bs.Write<byte>( 1 );

				for ( int i = 0; i < array.Length; i++ )
				{
					Serialize( ref bs, array.GetValue( i ) );
				}

				return;
			}

			bs.Write<byte>( 2 );
			var h = GetHandlerFor( et );
			Assert.NotNull( h, $"Couldn't find or create handler for '{et}'" );

			h.WriteTypeIdentifier( ref bs, et );

			for ( int i = 0; i < array.Length; i++ )
			{
				h.Serialize( ref bs, array.GetValue( i ) );
			}
		}

		// Grows as they're read: an element can take a lot more memory than the byte it has to be read from
		const int FirstElements = 1024;

		public override object Read( ref ByteStream bs, int depth ) => Read( ref bs, depth, null );

		internal override object Read( ref ByteStream bs, int depth, Type declared )
		{
			var element = declared is { IsSZArray: true } ? declared.GetElementType() : null;
			var len = ReadCount( ref bs );
			var type = bs.Read<byte>();

			if ( type == 1 )
			{
				var array = new object[Math.Min( len, FirstElements )];

				for ( int i = 0; i < len; i++ )
				{
					if ( i == array.Length ) Array.Resize( ref array, (int)Math.Min( len, i * 2L ) );

					var position = bs.Position;
					array[i] = Deserialize( ref bs, depth + 1, element );
					AssertAdvanced( ref bs, position );
				}

				return array;
			}

			if ( type == 2 )
			{
				var handler = GetHandlerFor( ref bs );

				var array = Array.CreateInstance( handler.TargetType, Math.Min( len, FirstElements ) );

				for ( int i = 0; i < len; i++ )
				{
					if ( i == array.Length )
					{
						var bigger = Array.CreateInstance( handler.TargetType, (int)Math.Min( len, i * 2L ) );
						Array.Copy( array, bigger, i );
						array = bigger;
					}

					var position = bs.Position;
					array.SetValue( handler.Deserialize( ref bs, depth + 1, element ), i );
					AssertAdvanced( ref bs, position );
				}

				return array;
			}

			throw new NotImplementedException();
		}
	}
}
