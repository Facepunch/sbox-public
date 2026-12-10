using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox
{
	internal abstract class StructArrayConverter : IDisposable
	{
		/// <summary>
		/// Copies <paramref name="len"/> bytes between two different arrays. CopyBlockUnaligned takes a uint
		/// length, so arrays over 4GB go in chunks.
		/// </summary>
		protected static void CopyBytes( ref byte dst, ref byte src, nuint len )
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

		protected int ElementSize { get; }

		public static StructArrayConverter Create( Type srcType, Type dstType )
		{
			var genType = typeof( StructArrayConverter<,> );
			var conType = genType.MakeGenericType( srcType, dstType );
			return (StructArrayConverter)Activator.CreateInstance( conType );
		}

		protected StructArrayConverter( Type srcType, int srcSize, Type dstType, int dstSize )
		{
			if ( srcSize != dstSize )
			{
				throw new Exception( $"Cannot construct a {nameof( StructArrayConverter )} with type arguments of " +
					$"{srcType} and {dstType} - structures are different sizes ({srcSize} vs {dstSize})." );
			}

			ElementSize = srcSize;
		}

		public void BlockCopy( Array src, Array dst, int count )
		{
			OnBlockCopy( src, dst, count );
		}

		protected abstract void OnBlockCopy( Array src, Array dst, int count );

		public void Dispose()
		{
			// 
		}
	}

	internal class StructArrayConverter<TSrc, TDst> : StructArrayConverter
		where TSrc : struct
		where TDst : struct
	{
		public StructArrayConverter() : base( typeof( TSrc ), Unsafe.SizeOf<TSrc>(), typeof( TDst ), Unsafe.SizeOf<TDst>() )
		{
			// Copying bytes into or out of references would forge or leak them
			if ( RuntimeHelpers.IsReferenceOrContainsReferences<TSrc>() || RuntimeHelpers.IsReferenceOrContainsReferences<TDst>() )
			{
				throw new NotSupportedException( $"Cannot block copy between {typeof( TSrc )} and {typeof( TDst )}: they contain references." );
			}
		}

		protected override void OnBlockCopy( Array src, Array dst, int count )
		{
			if ( src.GetType().GetElementType() != typeof( TSrc ) || dst.GetType().GetElementType() != typeof( TDst ) )
			{
				throw new ArgumentException( $"Expected arrays of {typeof( TSrc )} and {typeof( TDst )}, got {src.GetType()} and {dst.GetType()}." );
			}

			if ( src.Rank != dst.Rank )
			{
				throw new NotImplementedException( "Arrays must have same rank." );
			}

			if ( src.Length < count )
			{
				throw new ArgumentException( "Source array is too small.", nameof( src ) );
			}

			if ( dst.Length < count )
			{
				throw new ArgumentException( "Destination array is too small.", nameof( dst ) );
			}

			var byteCount = (uint)count * (nuint)ElementSize;

			ref var srcDataRef = ref MemoryMarshal.GetArrayDataReference( src );
			ref var dstDataRef = ref MemoryMarshal.GetArrayDataReference( dst );

			CopyBytes( ref dstDataRef, ref srcDataRef, byteCount );
		}
	}
}
