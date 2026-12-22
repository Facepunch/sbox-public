using NativeEngine;
using System.Runtime.InteropServices;

namespace Sandbox
{
	/// <summary>
	/// A mesh's index buffer, 32-bit indices in native memory (<see cref="NativeBytes"/>). They live here, and only here: the
	/// mesh reads back, saves and draws from them, and no render device holds a copy.
	/// </summary>
	internal struct IndexBufferHandle : IValid
	{
		public readonly bool IsValid => _data != null;
		public readonly bool IsLocked => _locked;
		public readonly int ElementCount => _elementCount;

		/// <summary>The buffer's indices' bytes. Keep it alive while reading its span.</summary>
		internal readonly NativeBytes Data => _data;

		/// <summary>The buffer's indices; valid only while <see cref="Data"/> is kept alive.</summary>
		private readonly Span<int> Indices => MemoryMarshal.Cast<byte, int>( _data.Span );

		private NativeBytes _data;
		private int _elementCount;
		private int _lockDataSize;
		private int _lockDataOffset;
		private bool _locked;

		private static readonly int ElementMax = int.MaxValue / 4;

		/// <summary>
		/// Create a index buffer with a number of indices
		/// </summary>
		public IndexBufferHandle( int indexCount, List<int> data ) : this( indexCount, CollectionsMarshal.AsSpan( data ) )
		{
		}

		/// <summary>
		/// Create a index buffer with a number of indices
		/// </summary>
		public IndexBufferHandle( int indexCount, Span<int> data = default )
		{
			if ( indexCount <= 0 )
				throw new ArgumentException( "Index buffer size can't be zero" );

			if ( indexCount > ElementMax )
				throw new ArgumentException( $"Too many elements for the index buffer. Maximum allowed is {ElementMax}" );

			if ( !data.IsEmpty && indexCount > data.Length )
				throw new ArgumentException( $"{nameof( indexCount )} exceeds {nameof( data )}" );

			var dataCount = data.Length;

			if ( dataCount > indexCount )
				dataCount = indexCount;

			_data = new NativeBytes( indexCount * sizeof( int ) );
			data[..dataCount].CopyTo( Indices );

			_elementCount = indexCount;
			_lockDataSize = 0;
			_lockDataOffset = 0;
			_locked = false;
		}

		/// <summary>
		/// Set data of this buffer
		/// </summary>
		public void SetData( List<int> data, int elementOffset = 0 )
		{
			SetData( CollectionsMarshal.AsSpan( data ), elementOffset );
		}

		/// <summary>
		/// Set data of this buffer
		/// </summary>
		public readonly void SetData( Span<int> data, int elementOffset = 0 )
		{
			if ( !IsValid )
				throw new InvalidOperationException( "Index buffer has not been created" );

			if ( _locked )
				throw new InvalidOperationException( "Index buffer is currently locked" );

			if ( data.Length == 0 )
				throw new ArgumentException( "Invalid data for index buffer" );

			if ( elementOffset < 0 )
				throw new ArgumentException( "Setting index buffer data out of range" );

			var elementCount = (long)data.Length;
			if ( elementCount > ElementMax )
				throw new ArgumentException( $"Too many elements for the index buffer. Maximum allowed is {ElementMax}." );

			long offset = elementOffset + elementCount;
			if ( offset > _elementCount )
				throw new ArgumentException( "Setting index buffer data out of range" );

			var elementSize = sizeof( int );
			var dataSize = elementCount * elementSize;
			var dataOffset = (long)elementOffset * elementSize;

			if ( dataSize > int.MaxValue || dataOffset > int.MaxValue )
				throw new OverflowException( "Calculated values exceed the range of int." );

			data.CopyTo( Indices[elementOffset..] );
		}

		/// <summary>
		/// Resize the index buffer. Its contents start again from zero, as a new buffer's do.
		/// </summary>
		public void SetSize( int elementCount )
		{
			if ( !IsValid )
				throw new InvalidOperationException( "Index buffer has not been created" );

			if ( _locked )
				throw new InvalidOperationException( "Index buffer is currently locked" );

			if ( elementCount <= 0 )
				throw new ArgumentException( "Index buffer size can't be zero" );

			if ( elementCount > ElementMax )
				throw new ArgumentException( $"Too many elements for the index buffer. Maximum allowed is {ElementMax}." );

			if ( elementCount == _elementCount )
				return;

			_data = new NativeBytes( elementCount * sizeof( int ) );
			_elementCount = elementCount;
		}

		public Span<int> Lock( int elementCount, int elementOffset )
		{
			if ( !IsValid )
				throw new InvalidOperationException( "Index buffer has not been created" );

			if ( _locked )
				throw new InvalidOperationException( "Index buffer is already locked" );

			if ( elementCount <= 0 )
				throw new ArgumentException( "Locking index buffer with zero element count" );

			if ( elementOffset < 0 )
				throw new ArgumentException( "Locking index buffer with negative element offset" );

			long offset = (long)elementOffset + elementCount;
			if ( offset > _elementCount )
				throw new ArgumentException( $"Locking index buffer outside elements allocated ({offset} > {_elementCount})" );

			var elementSize = sizeof( int );
			long dataSize = (long)elementCount * elementSize;
			long dataOffset = (long)elementOffset * elementSize;

			if ( dataSize > int.MaxValue || dataOffset > int.MaxValue )
				throw new OverflowException( "Calculated values exceed the range of int." );

			_lockDataSize = (int)dataSize;
			_lockDataOffset = (int)dataOffset;
			_locked = true;

			// A locked region starts from zero
			var region = Indices.Slice( elementOffset, elementCount );
			region.Clear();
			return region;
		}

		public void Unlock()
		{
			if ( !IsValid )
				return;

			if ( !_locked )
				return;

			_lockDataSize = 0;
			_lockDataOffset = 0;
			_locked = false;
		}

		public delegate void LockHandler( Span<int> data );

		/// <summary>
		/// Lock all the memory in this buffer so you can write to it
		/// </summary>
		public void Lock( LockHandler handler )
		{
			if ( _locked )
				throw new InvalidOperationException( "Index buffer is already locked" );

			var data = Lock( ElementCount, 0 );
			if ( _locked )
			{
				handler( data );
				Unlock();
			}
		}

		/// <summary>
		/// Lock a specific amount of the memory in this buffer so you can write to it
		/// </summary>
		public void Lock( int elementCount, LockHandler handler )
		{
			if ( _locked )
				throw new InvalidOperationException( "Index buffer is already locked" );

			var data = Lock( elementCount, 0 );
			if ( _locked )
			{
				handler( data );
				Unlock();
			}
		}

		/// <summary>
		/// Lock a region of memory in this buffer so you can write to it
		/// </summary>
		public void Lock( int elementOffset, int elementCount, LockHandler handler )
		{
			if ( _locked )
				throw new InvalidOperationException( "Index buffer is already locked" );

			var data = Lock( elementCount, elementOffset );
			if ( _locked )
			{
				handler( data );
				Unlock();
			}
		}
	}

	public partial class Mesh
	{
		private ref IndexBufferHandle ib => ref Buffers.Indices;

		/// <summary>
		/// Whether this mesh has an index buffer.
		/// </summary>
		public bool HasIndexBuffer => ib.IsValid;

		/// <summary>
		/// Number of indices this mesh has.
		/// </summary>
		public int IndexCount => HasIndexBuffer ? ib.ElementCount : 0;

		/// <summary>
		/// Create an empty index buffer, it can be resized later
		/// </summary>
		public void CreateIndexBuffer()
		{
			if ( ib.IsValid )
				throw new InvalidOperationException( "Index buffer has already been created" );

			// A zero sized index buffer isn't allowed, it gets created by SetIndexBufferSize
		}

		/// <summary>
		/// Create a index buffer with a number of indices
		/// </summary>
		public void CreateIndexBuffer( int indexCount, List<int> data )
		{
			CreateIndexBuffer( indexCount, CollectionsMarshal.AsSpan( data ) );
		}

		/// <summary>
		/// Create a index buffer with a number of indices
		/// </summary>
		public void CreateIndexBuffer( int indexCount, Span<int> data = default )
		{
			lock ( Buffers )
			{
				if ( ib.IsValid )
					throw new InvalidOperationException( "Index buffer has already been created" );

				ib = new( indexCount, data );

				// The indices are ours: the render mesh only learns its draws read buffer 0
				EditNative( NativeEdit.IndexBuffer, n => MeshGlue.SetMeshIndexBuffer( n ) );

				SetIndexRange( 0, ib.ElementCount );
			}
		}

		/// <summary>
		/// Set data of this buffer
		/// </summary>
		public void SetIndexBufferData( List<int> data, int elementOffset = 0 )
		{
			ib.SetData( CollectionsMarshal.AsSpan( data ), elementOffset );
		}

		/// <summary>
		/// Set data of this buffer
		/// </summary>
		public void SetIndexBufferData( Span<int> data, int elementOffset = 0 )
		{
			lock ( Buffers )
			{
				ib.SetData( data, elementOffset );
			}
		}

		/// <summary>
		/// Resize the index buffer.
		/// </summary>
		public void SetIndexBufferSize( int elementCount )
		{
			lock ( Buffers )
			{
				if ( !ib.IsValid )
				{
					ib = new( elementCount );
					EditNative( NativeEdit.IndexBuffer, n => MeshGlue.SetMeshIndexBuffer( n ) );
					SetIndexRange( 0, elementCount );
					return;
				}

				ib.SetSize( elementCount );
				EditNative( NativeEdit.IndexBuffer, n => MeshGlue.SetMeshIndexBuffer( n ) );
			}
		}

		// The handler runs outside the lock: the buffer's other users see it locked and refuse, and the bytes it
		// writes to stay alive even if they are swapped out meanwhile
		private void LockIndices( int? elementCount, int elementOffset, IndexBufferLockHandler handler )
		{
			Span<int> data;
			NativeBytes bytes;

			lock ( Buffers )
			{
				data = ib.Lock( elementCount ?? ib.ElementCount, elementOffset );
				bytes = ib.Data;
			}

			try
			{
				handler( data );
			}
			finally
			{
				lock ( Buffers )
				{
					ib.Unlock();
				}

				GC.KeepAlive( bytes );
			}
		}

		public delegate void IndexBufferLockHandler( Span<int> data );

		/// <summary>
		/// Lock all the memory in this buffer so you can write to it
		/// </summary>
		public void LockIndexBuffer( IndexBufferLockHandler handler )
		{
			LockIndices( null, 0, handler );
		}

		/// <summary>
		/// Lock a specific amount of the memory in this buffer so you can write to it
		/// </summary>
		public void LockIndexBuffer( int elementCount, IndexBufferLockHandler handler )
		{
			LockIndices( elementCount, 0, handler );
		}

		/// <summary>
		/// Lock a region of memory in this buffer so you can write to it
		/// </summary>
		public void LockIndexBuffer( int elementOffset, int elementCount, IndexBufferLockHandler handler )
		{
			LockIndices( elementCount, elementOffset, handler );
		}
	}
}
