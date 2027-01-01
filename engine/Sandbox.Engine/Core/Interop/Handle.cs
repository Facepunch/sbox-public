using Sandbox.Engine;
using System.Collections.Concurrent;
using System.Threading;

namespace Sandbox
{
	/// <summary>
	/// A base interface that all handles should use
	/// </summary>
	internal interface IHandle : IValid
	{
		internal bool HandleValid();
		internal void HandleInit( IntPtr ptr );
		internal void HandleDestroy();

		bool IValid.IsValid => HandleValid();

		/// <summary>
		/// Hands <paramref name="obj"/> to the next native object made on this thread, which binds its handle to it. Open one
		/// only around code that makes that native object; a null object opens nothing.
		/// </summary>
		internal static NextHandleScope MakeNextHandle( IHandle obj ) => new NextHandleScope( obj );

		internal ref struct NextHandleScope
		{
			IHandle self;
			IHandle last;

			public NextHandleScope( IHandle handle )
			{
				self = handle;
				if ( self is null ) return;

				last = HandleIndex.nextObject;
				HandleIndex.nextObject = self;
			}

			public void Dispose()
			{
				if ( self is null ) return;

				// No native object took it: the scope was opened around code that made none
				if ( HandleIndex.nextObject == self )
				{
					Log.Warning( $"NextHandleScope: no native object took the handle for {self.GetType()}" );
				}

				HandleIndex.nextObject = last;
			}
		}
	}

	/// <summary>
	/// This struct exists to differentiate the constructor of a handle object
	/// from the regular constructors. This way we can prevent clients creating
	/// the object manually, but still be able to create them at runtime.
	/// </summary>
	internal struct HandleCreationData
	{

	}

	/// <summary>
	/// An index that can convert from a handle (int) to a class. This is
	/// usually a static on your Handle object called HandleIndex.
	/// </summary>
	internal static class HandleIndex
	{
		static ConcurrentDictionary<int, IHandle> Index = new ConcurrentDictionary<int, IHandle>();
		static int lastIndex = 1;

		[ThreadStatic]
		internal static IHandle nextObject;

		public static int New<T>( IntPtr ptr, Func<HandleCreationData, T> createFunction ) where T : IHandle
		{
			T p;

			if ( nextObject != null )
			{
				p = (T)nextObject;
				nextObject = null;
			}
			else
			{
				p = createFunction( new HandleCreationData() );
			}

			p.HandleInit( ptr );

			var i = Interlocked.Increment( ref lastIndex );
			Index[i] = p;
			return i;
		}

		public static void Delete( int handle )
		{
			if ( !Index.TryRemove( handle, out var value ) )
				return;

			Assert.NotNull( value );
			value.HandleDestroy();
		}

		public static T Get<T>( int index ) where T : IHandle
		{
			if ( index < 0 )
				return default;

			if ( !Index.TryGetValue( index, out var handle ) )
				return default;

			if ( handle is T t )
			{
				return t;
			}

			Log.Warning( $"Couldn't find handle: {index} is {handle} - but wanted type {typeof( T )}" );
			return default;
		}

		internal static int RegisterHandle( IntPtr ptr, uint type )
		{
			var o = IToolsDll.Current?.RegisterHandle( ptr, type );
			if ( o != null && o.Value != -1 ) return o.Value;

			Log.Warning( $"RegisterHandle: Unhandled Handle Type {type} ({StringToken.GetValue( type )})" );
			return -1;
		}

		internal static void FreeHandle( int handle )
		{
			if ( handle < -1 )
			{
				Log.Warning( $"FreeHandle is {handle}" );
				return;
			}

			if ( handle < 0 )
				return;

			Delete( handle );
		}
	}
}
