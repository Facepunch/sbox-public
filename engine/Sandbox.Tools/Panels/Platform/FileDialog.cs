using Sandbox.UI;
using System;
using System.IO;

namespace Editor;

/// <summary>
/// The system's window for choosing files.
/// </summary>
public class FileDialog : Widget
{
	/// <summary>
	/// What the system is asked for.
	/// </summary>
	/// <param name="Mode">Which kind of thing can be chosen.</param>
	/// <param name="Save">It's for saving, so it may not exist yet.</param>
	/// <param name="Owner">The window it's in front of.</param>
	/// <param name="Title">Null for the system's own.</param>
	/// <param name="Path">Where to start, with a file name if one is suggested.</param>
	/// <param name="Filters">Name and extensions pairs, as in "Images|png;jpg|Everything|*".</param>
	internal readonly record struct Request( FileMode Mode, bool Save, IntPtr Owner, string Title, string Path, string Filters );

	/// <summary>
	/// Shows the window. Returns what was chosen, or null if nothing was.
	/// </summary>
	internal static Func<Request, Task<string[]>> ShowDialog { get; set; } = ShowSystemDialog;

	// Where the last one ended up
	static string _lastDirectory;

	readonly Widget _owner;

	FileMode _mode = FileMode.AnyFile;
	AcceptMode _accept = AcceptMode.AcceptOpen;
	string _directory;
	string _suffix = "";
	string _filter;
	List<string> _selected = new();

	public FileDialog( Widget parent ) : base( null )
	{
		_owner = parent;
	}

	/// <summary>
	/// Show it and wait until something is chosen. False if it was cancelled.
	/// </summary>
	public bool Execute()
	{
		var save = _accept == AcceptMode.AcceptSave;
		var filters = ParseNameFilter( _filter );
		var path = StartPath;

		while ( true )
		{
			var answer = ShowDialog( new Request( _mode, save, OwnerHandle, string.IsNullOrEmpty( Title ) ? null : Title, path, filters ) );
			NestedLoop.RunWhile( () => !answer.IsCompleted, takesInput: false );

			if ( !answer.IsCompletedSuccessfully || answer.Result is not { Length: > 0 } files ) return false;

			if ( save && _mode != FileMode.Directory )
			{
				var file = WithSuffix( files[0], filters );

				// They were asked about replacing the name they typed, not this one. Suggest it, so that they are.
				if ( file != files[0] && File.Exists( file ) )
				{
					path = file;
					continue;
				}

				files = [file];
			}

			_selected = files.Select( Clean ).ToList();
			_directory = _mode == FileMode.Directory ? _selected[0] : Clean( Path.GetDirectoryName( files[0] ) );
			_lastDirectory = _directory;
			return true;
		}
	}

	public string Title
	{
		get => WindowTitle;
		set => WindowTitle = value;
	}

	/// <summary>
	/// What was chosen, or suggested.
	/// </summary>
	public string SelectedFile => _selected.Count > 0 ? _selected[0] : Directory;

	public string Directory
	{
		get => _directory ?? _lastDirectory ?? Clean( Environment.CurrentDirectory );
		set => _directory = string.IsNullOrEmpty( value ) ? null : Clean( Path.GetFullPath( value ) );
	}

	/// <summary>
	/// Added to a name that's typed without one.
	/// </summary>
	public string DefaultSuffix
	{
		get => _suffix;
		set => _suffix = value?.TrimStart( '.' ) ?? "";
	}

	public List<string> SelectedFiles => _selected.Count > 0 ? new( _selected ) : [Directory];

	/// <summary>
	/// The kinds of file to show, as in "Images (*.png *.jpg);;Everything (*)".
	/// </summary>
	public void SetNameFilter( string text ) => _filter = text;

	public void SetFindDirectory() => _mode = FileMode.Directory;
	public void SetFindFile() => _mode = FileMode.AnyFile;
	public void SetFindExistingFile() => _mode = FileMode.ExistingFile;
	public void SetFindExistingFiles() => _mode = FileMode.ExistingFiles;

	public void SetModeOpen() => _accept = AcceptMode.AcceptOpen;
	public void SetModeSave() => _accept = AcceptMode.AcceptSave;

	/// <summary>
	/// Suggest a file, in the directory unless it's a whole path.
	/// </summary>
	public void SelectFile( string file )
	{
		_selected.Clear();
		if ( string.IsNullOrEmpty( file ) ) return;

		if ( Path.IsPathFullyQualified( file ) ) Directory = Path.GetDirectoryName( file );
		_selected.Add( Clean( Path.GetFullPath( file, Directory ) ) );
	}

	string StartPath
	{
		get
		{
			// The directory can be set after the file
			if ( _selected.Count > 0 && _mode != FileMode.Directory ) return ForSystem( Path.Combine( Directory, Path.GetFileName( _selected[0] ) ) );

			// Without the slash it would be a file to look for in the one above
			return Path.TrimEndingDirectorySeparator( ForSystem( Directory ) ) + Path.DirectorySeparatorChar;
		}
	}

	IntPtr OwnerHandle
	{
		get
		{
			var window = (_owner.IsValid() ? _owner.GetWindow() : null) ?? WidgetInput.ActiveWindow;
			return window?.Host?.Native is WidgetWindow { IsOpen: true } native ? native.Handle : PanelWindow.Focused?.Handle ?? IntPtr.Zero;
		}
	}

	static string Clean( string path ) => path?.Replace( '\\', '/' );
	static string ForSystem( string path ) => OperatingSystem.IsWindows() ? path.Replace( '/', '\\' ) : path;

	string WithSuffix( string file, string filters )
	{
		if ( _suffix.Length == 0 || file.EndsWith( '.' + _suffix, StringComparison.OrdinalIgnoreCase ) ) return file;

		// Any of the kinds it offers will do. If it offers everything, so will any extension.
		var extensions = Extensions( filters );
		var ends = extensions.Count == 0 || extensions.Contains( "*" )
			? Path.HasExtension( file )
			: extensions.Any( x => file.EndsWith( '.' + x, StringComparison.OrdinalIgnoreCase ) );

		return ends ? file : $"{file}.{_suffix}";
	}

	static List<string> Extensions( string filters )
	{
		var parts = filters?.Split( '|' ) ?? [];
		var extensions = new List<string>();
		for ( var i = 1; i < parts.Length; i += 2 ) extensions.AddRange( parts[i].Split( ';' ) );
		return extensions;
	}

	/// <summary>
	/// "Images (*.png *.jpg);;Everything (*)" as "Images (*.png *.jpg)|png;jpg|Everything (*)|*". Null if there's nothing in it.
	/// </summary>
	internal static string ParseNameFilter( string filter )
	{
		if ( string.IsNullOrWhiteSpace( filter ) ) return null;

		var parts = new List<string>();

		foreach ( var entry in filter.Split( ";;", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			var open = entry.LastIndexOf( '(' );
			var close = entry.LastIndexOf( ')' );
			var patterns = open >= 0 && close > open ? entry[(open + 1)..close] : entry;

			var extensions = patterns.Split( [' ', ';'], StringSplitOptions.RemoveEmptyEntries ).Select( ToExtension ).Distinct().ToArray();
			if ( extensions.Length == 0 ) continue;

			parts.Add( entry.Replace( '|', '/' ) );
			parts.Add( extensions.Contains( "*" ) ? "*" : string.Join( ';', extensions ) );
		}

		return parts.Count > 0 ? string.Join( '|', parts ) : null;
	}

	/// <summary>
	/// The system only takes extensions. Anything cleverer shows everything.
	/// </summary>
	static string ToExtension( string pattern )
	{
		var extension = pattern.StartsWith( "*." ) ? pattern[2..] : "";
		return extension.Length > 0 && extension.All( c => char.IsAsciiLetterOrDigit( c ) || c is '-' or '_' or '.' ) ? extension : "*";
	}

	static async Task<string[]> ShowSystemDialog( Request request )
	{
		if ( request.Mode == FileMode.Directory ) return One( await PanelWindowDialogs.PickFolder( request.Owner, request.Path, request.Title ) );
		if ( request.Save ) return One( await PanelWindowDialogs.PickSaveFile( request.Owner, request.Path, request.Filters, request.Title ) );
		if ( request.Mode == FileMode.ExistingFiles ) return await PanelWindowDialogs.PickOpenFiles( request.Owner, request.Path, request.Filters, request.Title );
		return One( await PanelWindowDialogs.PickOpenFile( request.Owner, request.Path, request.Filters, request.Title ) );

		static string[] One( string file ) => file is null ? null : [file];
	}

	internal enum ViewMode { Detail, List }
	internal enum FileMode { AnyFile, ExistingFile, Directory, ExistingFiles }
	internal enum AcceptMode { AcceptOpen, AcceptSave }
	internal enum DialogLabel { LookIn, FileName, FileType, Accept, Reject }
	internal enum Option
	{
		ShowDirsOnly = 0x00000001,
		DontResolveSymlinks = 0x00000002,
		DontConfirmOverwrite = 0x00000004,
		DontUseNativeDialog = 0x00000010,
		ReadOnly = 0x00000020,
		HideNameFilterDetails = 0x00000040,
		DontUseCustomDirectoryIcons = 0x00000080
	};
}
