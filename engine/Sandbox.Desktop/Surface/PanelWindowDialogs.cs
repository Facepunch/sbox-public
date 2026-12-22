using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Sandbox.UI;

/// <summary>
/// SDL file dialogs, with one request at a time. Results return to the main thread before completing the task.
/// </summary>
internal static class PanelWindowDialogs
{
	static Request pending;

	internal static Task<string> PickFolder( IntPtr window, string defaultPath, string title = null ) => First( Show( window, defaultPath, null, folder: true, title: title ) );
	internal static Task<string> PickOpenFile( IntPtr window, string defaultPath, string filters, string title = null ) => First( Show( window, defaultPath, filters, title: title ) );
	internal static Task<string[]> PickOpenFiles( IntPtr window, string defaultPath, string filters, string title = null ) => Show( window, defaultPath, filters, many: true, title: title );
	internal static Task<string> PickSaveFile( IntPtr window, string defaultPath, string filters, string title = null ) => First( Show( window, defaultPath, filters, save: true, title: title ) );

	static async Task<string> First( Task<string[]> files ) => (await files)?[0];

	static unsafe Task<string[]> Show( IntPtr window, string defaultPath, string filters, bool folder = false, bool save = false, bool many = false, string title = null )
	{
		ThreadSafe.AssertIsMainThread();
		// Treat another request like cancellation; it must never receive the first dialog's selection.
		if ( pending is not null ) return Task.FromResult<string[]>( null );

		// SDL treats the last path component as a filename unless the directory ends in a separator.
		if ( !folder && !save && !Path.EndsInDirectorySeparator( defaultPath ) && Directory.Exists( defaultPath ) )
			defaultPath += Path.DirectorySeparatorChar;

		var request = new Request( defaultPath, filters );
		pending = request;
		try
		{
			var callback = (IntPtr)(delegate* unmanaged[Cdecl]< IntPtr, IntPtr, int, void >)&OnResult;
			var userdata = GCHandle.ToIntPtr( request.Handle );
			if ( title is not null )
				ShowWithTitle( request, callback, userdata, window, folder, save, many, title );
			else if ( folder )
				Sdl.ShowOpenFolderDialogAt( callback, userdata, window, request.DefaultPath );
			else if ( save )
				Sdl.ShowSaveFileDialog( callback, userdata, window, (IntPtr)request.Filters, request.FilterCount, request.DefaultPath );
			else
				Sdl.ShowOpenFileDialog( callback, userdata, window, (IntPtr)request.Filters, request.FilterCount, request.DefaultPath, many );
		}
		catch
		{
			pending = null;
			request.Dispose();
			throw;
		}
		// SDL may invoke the callback before Show returns, so keep this request's task, not pending's.
		return request.Completion.Task;
	}

	static unsafe void ShowWithTitle( Request request, IntPtr callback, IntPtr userdata, IntPtr window, bool folder, bool save, bool many, string title )
	{
		var properties = Sdl.CreateProperties();
		try
		{
			Sdl.SetStringProperty( properties, "SDL.filedialog.title", title );
			Sdl.SetPointerProperty( properties, "SDL.filedialog.window", window );
			Sdl.SetPointerProperty( properties, "SDL.filedialog.filters", (IntPtr)request.Filters );
			Sdl.SetNumberProperty( properties, "SDL.filedialog.nfilters", request.FilterCount );
			Sdl.SetBooleanProperty( properties, "SDL.filedialog.many", many );
			if ( request.DefaultPath != IntPtr.Zero ) Sdl.SetStringProperty( properties, "SDL.filedialog.location", Marshal.PtrToStringUTF8( request.DefaultPath ) );

			Sdl.ShowFileDialogWithProperties( folder ? 2 : save ? 1 : 0, callback, userdata, properties );
		}
		finally
		{
			// It has taken what it needs
			Sdl.DestroyProperties( properties );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnResult( IntPtr userdata, IntPtr files, int filter )
	{
		try
		{
			var request = (Request)GCHandle.FromIntPtr( userdata ).Target;
			var paths = new List<string>();
			try
			{
				// A null-terminated list of UTF-8 paths, or null on error
				for ( var i = 0; files != IntPtr.Zero && Marshal.ReadIntPtr( files, i * IntPtr.Size ) is var file && file != IntPtr.Zero; i++ )
				{
					if ( Marshal.PtrToStringUTF8( file ) is { Length: > 0 } path ) paths.Add( path );
				}
			}
			finally
			{
				request.Dispose();
				MainThread.Queue( () =>
				{
					pending = null;
					request.Completion.TrySetResult( paths.Count > 0 ? paths.ToArray() : null );
				} );
			}
		}
		catch ( Exception e ) { Log.Warning( e, "Panel window file dialog callback failed" ); }
	}

	/// <summary>
	/// SDL retains filters and paths until the callback. Keep their UTF-8 storage and callback context alive with the request.
	/// </summary>
	sealed unsafe class Request : IDisposable
	{
		internal readonly TaskCompletionSource<string[]> Completion = new();
		internal GCHandle Handle;
		internal IntPtr DefaultPath;
		internal Sdl.DialogFileFilter* Filters;
		internal int FilterCount;

		internal Request( string defaultPath, string filters )
		{
			try
			{
				DefaultPath = string.IsNullOrEmpty( defaultPath ) ? IntPtr.Zero : Marshal.StringToCoTaskMemUTF8( defaultPath );
				// Name and extension-list pairs: "Scene files|scene;prefab|All files|*".
				var parts = filters?.Split( '|' ) ?? [];
				FilterCount = parts.Length / 2;
				if ( FilterCount > 0 )
				{
					Filters = (Sdl.DialogFileFilter*)NativeMemory.AllocZeroed( (nuint)FilterCount, (nuint)sizeof( Sdl.DialogFileFilter ) );
					for ( int i = 0; i < FilterCount; i++ )
					{
						Filters[i].Name = Marshal.StringToCoTaskMemUTF8( parts[i * 2] );
						Filters[i].Pattern = Marshal.StringToCoTaskMemUTF8( parts[i * 2 + 1] );
					}
				}
				Handle = GCHandle.Alloc( this );
			}
			catch
			{
				Dispose();
				throw;
			}
		}

		public void Dispose()
		{
			if ( Filters != null )
			{
				for ( int i = 0; i < FilterCount; i++ )
				{
					Marshal.FreeCoTaskMem( Filters[i].Name );
					Marshal.FreeCoTaskMem( Filters[i].Pattern );
				}
				NativeMemory.Free( Filters );
				Filters = null;
			}
			Marshal.FreeCoTaskMem( DefaultPath );
			DefaultPath = IntPtr.Zero;
			if ( Handle.IsAllocated ) Handle.Free();
		}
	}
}
