using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox
{
	// A generic converter closed over both versions makes the new assembly's loader keep the old one alive.
	// Inspect each type separately so clearing the upgrader's cache releases the pair.
	internal sealed class StructArrayConverter
	{
		static readonly MethodInfo ContainsReferences = typeof( RuntimeHelpers ).GetMethod( nameof( RuntimeHelpers.IsReferenceOrContainsReferences ) );

		readonly Type srcType;
		readonly Type dstType;
		readonly int elementSize;

		static bool HasReferences( Type type ) => ContainsReferences.MakeGenericMethod( type ).CreateDelegate<Func<bool>>()();

		public StructArrayConverter( Type srcType, Type dstType )
		{
			// Copying bytes into or out of references would forge or leak them
			if ( HasReferences( srcType ) || HasReferences( dstType ) )
			{
				throw new NotSupportedException( $"Cannot block copy between {srcType} and {dstType}: they contain references." );
			}

			var srcSize = srcType.GetManagedSize();
			var dstSize = dstType.GetManagedSize();
			if ( srcSize != dstSize )
			{
				throw new Exception( $"Cannot construct a {nameof( StructArrayConverter )} with type arguments of " +
					$"{srcType} and {dstType} - structures are different sizes ({srcSize} vs {dstSize})." );
			}

			this.srcType = srcType;
			this.dstType = dstType;
			elementSize = srcSize;
		}

		/// <summary>
		/// Copies <paramref name="len"/> bytes between two different arrays. CopyBlockUnaligned takes a uint
		/// length, so arrays over 4GB go in chunks.
		/// </summary>
		static void CopyBytes( ref byte dst, ref byte src, nuint len )
		{
			while ( len > 0 )
			{
				var chunk = (uint)Math.Min( len, uint.MaxValue );
				Unsafe.CopyBlockUnaligned( ref dst, ref src, chunk );
				dst = ref Unsafe.Add( ref dst, (nuint)chunk );
				src = ref Unsafe.Add( ref src, (nuint)chunk );
				len -= chunk;
			}
		}

		public void BlockCopy( Array src, Array dst, int count )
		{
			if ( src.GetType().GetElementType() != srcType || dst.GetType().GetElementType() != dstType )
			{
				throw new ArgumentException( $"Expected arrays of {srcType} and {dstType}, got {src.GetType()} and {dst.GetType()}." );
			}

			if ( src.Rank != dst.Rank )
			{
				throw new NotImplementedException( "Arrays must have same rank." );
			}

			ArgumentOutOfRangeException.ThrowIfNegative( count );

			if ( src.Length < count )
			{
				throw new ArgumentException( "Source array is too small.", nameof( src ) );
			}

			if ( dst.Length < count )
			{
				throw new ArgumentException( "Destination array is too small.", nameof( dst ) );
			}

			var byteCount = (nuint)count * (nuint)elementSize;

			ref var srcDataRef = ref MemoryMarshal.GetArrayDataReference( src );
			ref var dstDataRef = ref MemoryMarshal.GetArrayDataReference( dst );

			CopyBytes( ref dstDataRef, ref srcDataRef, byteCount );
		}
	}
}
