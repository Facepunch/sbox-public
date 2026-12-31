global using Sandbox;
global using System.Collections.Generic;
global using System.Linq;
global using static DesktopTests.EditorGlobals;

using System;
using System.Threading.Tasks;

// Paint and Pixmap are compiled straight into these tests, which don't load the editor. This is what they use of it.

namespace DesktopTests
{
	static class EditorGlobals
	{
		public static Sandbox.Diagnostics.Logger Log { get; } = new( "tools" );
	}
}

namespace Editor
{
	static class Theme
	{
		public const string DefaultFont = "Inter";
		public const string HeadingFont = "Inter";
	}

	static class FileSystem
	{
		public static BaseFileSystem WebCache => throw new NotSupportedException();
	}

	static class EditorUtility
	{
		public static Task DownloadAsync( string url, string path, System.Threading.CancellationToken token ) => throw new NotSupportedException();
		public static void RedrawActiveWindow() { }
	}
}

namespace Sandbox.Engine
{
	static class EngineLoop
	{
		public static readonly List<IDisposable> FrameEnd = new();

		public static void DisposeAtFrameEnd( IDisposable disposable )
		{
			lock ( FrameEnd ) FrameEnd.Add( disposable );
		}

		public static void EndFrame()
		{
			lock ( FrameEnd )
			{
				foreach ( var item in FrameEnd ) item.Dispose();
				FrameEnd.Clear();
			}
		}
	}
}
