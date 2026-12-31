using Sandbox.Internal;
using System;

namespace Editor;

/// <summary>
/// Contains drag and drop data for tool widgets. See <see cref="Widget.DragEvent"/>.
/// </summary>
public partial class DragData : QObject
{
	const string FilePrefix = "file:///";

	/// <summary>
	/// What's being dragged out of one of our widgets, wherever the mouse is.
	/// </summary>
	internal static DragData Current { get; set; }

	readonly List<Uri> _urls = new();
	string _text;

	public DragData()
	{
		Initialize();
	}

	/// <summary>
	/// What another program is dragging over us.
	/// </summary>
	internal DragData( IReadOnlyList<string> files, string text ) : this()
	{
		foreach ( var file in files ?? [] )
		{
			if ( Uri.TryCreate( file, UriKind.Absolute, out var url ) ) _urls.Add( url );
		}

		_text = string.IsNullOrEmpty( text ) ? null : text;

		// A link out of a browser is just text by now
		if ( _urls.Count == 0 && IsLink( text ) && Uri.TryCreate( text.Trim(), UriKind.Absolute, out var link ) )
			_urls.Add( link );
	}

	static bool IsLink( string text )
	{
		if ( string.IsNullOrEmpty( text ) || text.Trim().Any( char.IsWhiteSpace ) ) return false;

		text = text.Trim();
		return text.StartsWith( "https://", StringComparison.OrdinalIgnoreCase ) || text.StartsWith( "http://", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>
	/// An object that can be used to pass drag and drop data
	/// </summary>
	public object Object { get; set; }

	/// <summary>
	/// Text data of the drag and drop event. If there's none it's the URLs, a line each.
	/// </summary>
	public string Text
	{
		get => _text ?? string.Join( '\n', _urls.Select( ToText ) );
		set => _text = value;
	}

	/// <summary>
	/// HTML data of the drag and drop event, if any.
	/// </summary>
	public string Html { get; set; } = "";

	/// <summary>
	/// URL data of the drag and drop event, if any.
	/// </summary>
	public Uri Url
	{
		get => _urls.Count > 0 ? _urls[0] : null;
		set
		{
			_urls.Clear();
			if ( value is not null ) _urls.Add( WithHashInPath( value ) );
		}
	}

	/// <summary>
	/// A hash is fine in a file name, but in a URL it ends the path.
	/// </summary>
	static Uri WithHashInPath( Uri url )
	{
		if ( !url.IsAbsoluteUri || !url.IsFile || url.Fragment.Length == 0 ) return url;
		return Uri.TryCreate( url.ToString().Replace( "#", "%23" ), UriKind.Absolute, out var fixedUrl ) ? fixedUrl : url;
	}

	static string ToText( Uri url )
	{
		if ( !url.IsAbsoluteUri || !url.IsFile ) return url.ToString();

		var path = url.LocalPath.Replace( '\\', '/' );
		return url.IsUnc ? $"file:{path}" : FilePrefix + path.TrimStart( '/' );
	}

	/// <summary>
	/// Whether the drag data has at least 1 file or folder.
	/// </summary>
	public bool HasFileOrFolder => Text.StartsWith( FilePrefix ) || IsFile( Url );

	static bool IsFile( Uri url ) => url is { IsAbsoluteUri: true, IsFile: true };

	/// <summary>
	/// The first file or folder in the drag data.
	/// </summary>
	public string FileOrFolder => IsFile( Url ) ? Url.LocalPath : ToPath( Text );

	/// <summary>
	/// The path in a file URL, or null if it's something else.
	/// </summary>
	static string ToPath( string text )
	{
		if ( text.Length <= FilePrefix.Length || !text.StartsWith( FilePrefix ) ) return null;

		// Without a drive the last slash belongs to the path
		return text[(OperatingSystem.IsWindows() ? FilePrefix.Length : FilePrefix.Length - 1)..];
	}

	/// <summary>
	/// All files and folders in the drag data.
	/// </summary>
	public string[] Files
	{
		get
		{
			var lines = Text.Split( '\n' );

			// Only one file, so just use FileOrFolder.
			if ( lines.Length < 2 ) return [FileOrFolder];

			var hasFile = HasFileOrFolder;
			var files = new List<string>();

			foreach ( var line in lines )
			{
				if ( ToPath( line ) is { } path ) files.Add( path );

				// If URL is a file, and the text has a dot, it's probably a file
				else if ( hasFile && line.Contains( '.' ) ) files.Add( line );
			}

			return files.ToArray();
		}
	}

	/// <summary>
	/// The files as another program would take them: whole paths that exist.
	/// </summary>
	internal string[] FilesOnDisk()
	{
		var files = new List<string>();

		foreach ( var url in _urls )
		{
			if ( IsFile( url ) ) Add( url.LocalPath );
		}

		foreach ( var line in Text.Split( '\n' ) )
		{
			var path = (ToPath( line ) ?? line).Trim();
			if ( System.IO.Path.IsPathFullyQualified( path ) ) Add( path );
		}

		return files.ToArray();

		void Add( string path )
		{
			path = System.IO.Path.GetFullPath( path );
			if ( files.Contains( path, StringComparer.OrdinalIgnoreCase ) || !System.IO.Path.Exists( path ) ) return;
			files.Add( path );
		}
	}

	/// <summary>
	/// Helper for finding instances of type <typeparamref name="T"/> in <see cref="Object"/>.
	/// Will find matches if <see cref="Object"/> is of type <typeparamref name="T"/>, is
	/// an <see cref="IEnumerable"/> with <typeparamref name="T"/> items, or a <see cref="SerializedObject"/>
	/// with <typeparamref name="T"/> targets.
	/// </summary>
	public IEnumerable<T> OfType<T>()
	{
		return Object switch
		{
			SerializedObject { Targets: { } targets } => targets.OfType<T>(),
			IEnumerable enumerable => typeof( T ) == typeof( object ) ? enumerable.Cast<T>() : enumerable.OfType<T>(),
			T value => new[] { value },
			_ => Enumerable.Empty<T>()
		};
	}

	/// <summary>
	/// Helper for finding instances of type <paramref name="type"/> in <see cref="Object"/>.
	/// Will find matches if <see cref="Object"/> is of type <paramref name="type"/>, is
	/// an <see cref="IEnumerable"/> with <paramref name="type"/> items, or a <see cref="SerializedObject"/>
	/// with <paramref name="type"/> targets.
	/// </summary>
	public IEnumerable<object> OfType( Type type )
	{
		return Object switch
		{
			SerializedObject { Targets: { } targets } => targets.Where( type.IsInstanceOfType ),
			IEnumerable enumerable => type == typeof( object ) ? enumerable.Cast<object>() : enumerable.OfType<object>().Where( type.IsInstanceOfType ),
			_ when type.IsInstanceOfType( Object ) => new[] { Object },
			_ => Enumerable.Empty<object>()
		};
	}
}
