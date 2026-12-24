using Borealis.Slang;
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Editor;

/// <summary>
/// A <c>.vmat</c> open for editing, with undo. The file is kept as written: nothing changes on load or save but the values
/// edited, in the file's own style, and a file saved unedited is the same bytes. Edits name an undo group to merge into one
/// step (every change of one slider drag), until <see cref="EndUndoGroup"/> or an edit of another group.
/// </summary>
public sealed class MaterialDocument
{
	readonly struct Step( VmatText before, string name, string group )
	{
		public VmatText Before { get; } = before;
		public string Name { get; } = name;
		public string Group { get; } = group;
	}

	readonly List<Step> undo = new();
	readonly List<Step> redo = new();
	VmatText text;
	string savedText;
	bool savedByteOrderMark;
	bool groupOpen;

	/// <summary>Where it was loaded from or last saved to; null for a new one.</summary>
	public string Path { get; private set; }

	/// <summary>Whether the file starts with a UTF-8 byte order mark, which saving keeps.</summary>
	public bool HasByteOrderMark { get; private set; }

	/// <summary>The material's text as it stands.</summary>
	public string Text => text.Text;

	/// <summary>Whether it differs from what was loaded or last saved.</summary>
	public bool IsDirty => text.Text != savedText;

	/// <summary>The text as it was loaded or last saved.</summary>
	public string SavedText => savedText;

	/// <summary>Called after every change: an edit, an undo or redo, a revert.</summary>
	public event Action Changed;

	MaterialDocument( string text, string path, bool byteOrderMark )
	{
		this.text = VmatText.Parse( text );
		savedText = this.text.Text;
		Path = path;
		HasByteOrderMark = byteOrderMark;
		savedByteOrderMark = byteOrderMark;
	}

	/// <summary>A material from its file.</summary>
	public static MaterialDocument Load( string path )
	{
		var bytes = File.ReadAllBytes( path );
		return FromBytes( bytes, path );
	}

	/// <summary>A material from a file's bytes (UTF-8, with or without a byte order mark).</summary>
	public static MaterialDocument FromBytes( ReadOnlySpan<byte> bytes, string path = null )
	{
		var bom = bytes.StartsWith( Preamble );
		return new MaterialDocument( Encoding.UTF8.GetString( bom ? bytes[Preamble.Length..] : bytes ), path, bom );
	}

	/// <summary>A material from its text.</summary>
	public static MaterialDocument FromText( string text, string path = null ) => new( text ?? "", path, false );

	/// <summary>A new material using <paramref name="shader"/> (<c>shaders/standard.shader</c>), in the style the material editor writes.</summary>
	public static MaterialDocument Create( string shader ) => FromText( $"// THIS FILE IS AUTO-GENERATED\n\nLayer0\n{{\n\tshader \"{shader}\"\n}}\n" );

	static ReadOnlySpan<byte> Preamble => [0xEF, 0xBB, 0xBF];

	/// <summary>The file's bytes as they stand.</summary>
	public byte[] ToBytes()
	{
		var body = Encoding.UTF8.GetBytes( text.Text );
		if ( !HasByteOrderMark ) return body;
		var bytes = new byte[Preamble.Length + body.Length];
		Preamble.CopyTo( bytes );
		body.CopyTo( bytes, Preamble.Length );
		return bytes;
	}

	/// <summary>Write it to <paramref name="path"/> (or where it came from) and count it as saved.</summary>
	public void Save( string path = null )
	{
		path ??= Path ?? throw new InvalidOperationException( "A new material needs a path to save to" );
		var sameFile = Path is not null && string.Equals( System.IO.Path.GetFullPath( path ), System.IO.Path.GetFullPath( Path ), StringComparison.OrdinalIgnoreCase );
		// Hold off other writers from the conflict check through the write. Never truncate a changed file.
		using ( var file = new FileStream( path, sameFile ? FileMode.Open : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read ) )
		{
			if ( sameFile )
			{
				using var bytes = new MemoryStream();
				file.CopyTo( bytes );
				if ( !MatchesSaved( bytes.ToArray() ) ) throw new IOException( "The material changed on disk. Revert to reload it before saving, or save your edits as a new material." );
			}

			file.Position = 0;
			file.Write( ToBytes() );
			file.SetLength( file.Position );
			file.Flush( true );
		}
		Path = path;
		savedText = text.Text;
		savedByteOrderMark = HasByteOrderMark;
		EndUndoGroup();
	}

	bool MatchesSaved( byte[] bytes )
	{
		var bom = bytes.AsSpan().StartsWith( Preamble );
		return bom == savedByteOrderMark && Encoding.UTF8.GetString( bom ? bytes.AsSpan( Preamble.Length ) : bytes ) == savedText;
	}

	/// <summary>Whether the source was changed or deleted since it was read or saved.</summary>
	public bool HasExternalChanges => Path is not null && (!File.Exists( Path ) || !MatchesSaved( File.ReadAllBytes( Path ) ));

	/// <summary>Read the source again. An explicit revert is undoable; a clean external reload clears stale history.</summary>
	public void Reload( bool undoable = false )
	{
		var loaded = Load( Path ?? throw new InvalidOperationException( "A new material has no file to reload" ) );
		savedText = loaded.Text;
		HasByteOrderMark = savedByteOrderMark = loaded.HasByteOrderMark;
		if ( undoable )
		{
			var unchanged = text.Text == loaded.Text;
			Apply( loaded.text, "Revert", null );
			if ( unchanged ) Changed?.Invoke();
		}
		else
		{
			text = loaded.text;
			undo.Clear();
			redo.Clear();
			EndUndoGroup();
			Changed?.Invoke();
		}
	}

	/// <summary>The shader it uses, as written (<c>shaders/standard.shader</c>).</summary>
	public string Shader
	{
		get => Get( "shader" );
		set => Set( "shader", value, name: "Change shader" );
	}

	/// <summary>
	/// A value by key (case-insensitive): of the material, or of a block in it (<c>Attributes</c>,
	/// <c>SystemAttributes</c>). Null when it isn't set.
	/// </summary>
	public string Get( string key, string block = null ) => text.Get( key, block );

	/// <summary>
	/// Set a value (null removes it), as one undo step, or merged into the open step of the same <paramref name="group"/>.
	/// Setting what it is already changes nothing and makes no step.
	/// </summary>
	public void Set( string key, string value, string block = null, string group = null, string name = null )
	{
		var next = value is null ? text.Remove( key, block ) : text.Set( key, value, block );
		Apply( next, name ?? $"Change {key}", group );
	}

	/// <summary>The material's value of a feature (<c>F_TRANSLUCENT</c>); 0 when it doesn't set one.</summary>
	public int GetFeature( string feature ) => int.TryParse( Get( feature ), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value ) ? value : 0;

	/// <summary>Set a feature's value, as one undo step.</summary>
	public void SetFeature( string feature, int value ) => Set( feature, value.ToString( CultureInfo.InvariantCulture ), name: $"Change {feature}" );

	/// <summary>The features the material sets, by name.</summary>
	public IReadOnlyDictionary<string, int> Features
	{
		get
		{
			var features = new Dictionary<string, int>( StringComparer.Ordinal );
			foreach ( var (key, value) in text.Values )
				if ( key.StartsWith( "F_", StringComparison.Ordinal ) && int.TryParse( value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number ) ) features[key] = number;
			return features;
		}
	}

	/// <summary>A number the material sets; <paramref name="fallback"/> when it isn't set or isn't a number.</summary>
	public float GetFloat( string key, float fallback = 0 ) => float.TryParse( Get( key ), NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ? value : fallback;

	/// <summary>Set a number (<c>"0.250"</c>), merged into the open step of <paramref name="group"/> when one is given.</summary>
	public void SetFloat( string key, float value, string group = null ) => Set( key, FormatFloat( value ), group: group );

	/// <summary>A vector the material sets (<c>"[1 0.5 0 1]"</c>), four components, missing ones 0; null when it isn't set.</summary>
	public float[] GetVector( string key ) => Get( key ) is { } value ? VmatSource.Vector( value ) : null;

	/// <summary>Set a vector (<c>"[1.000000 0.500000 0.000000 1.000000]"</c>), merged into the open step of <paramref name="group"/> when one is given.</summary>
	public void SetVector( string key, ReadOnlySpan<float> values, string group = null )
	{
		var text = new StringBuilder( "[" );
		for ( int i = 0; i < 4; i++ )
			text.Append( i > 0 ? " " : "" ).Append( (i < values.Length ? values[i] : 0).ToString( "F6", CultureInfo.InvariantCulture ) );
		Set( key, text.Append( ']' ).ToString(), group: group );
	}

	/// <summary>A number as the material editor writes one: three decimals at least, six at most.</summary>
	public static string FormatFloat( float value ) => value.ToString( "0.000###", CultureInfo.InvariantCulture );

	/// <summary>Whether there's a step to undo.</summary>
	public bool CanUndo => undo.Count > 0;

	/// <summary>Whether there's a step to redo.</summary>
	public bool CanRedo => redo.Count > 0;

	/// <summary>The name of the step <see cref="Undo"/> undoes; null when there's none.</summary>
	public string UndoName => undo.Count > 0 ? undo[^1].Name : null;

	/// <summary>The name of the step <see cref="Redo"/> redoes; null when there's none.</summary>
	public string RedoName => redo.Count > 0 ? redo[^1].Name : null;

	/// <summary>Close the open undo group: the next edit is a step of its own, whatever its group. Call it when a drag ends.</summary>
	public void EndUndoGroup() => groupOpen = false;

	/// <summary>Undo the last step.</summary>
	public void Undo()
	{
		if ( undo.Count == 0 ) return;
		var step = undo[^1];
		undo.RemoveAt( undo.Count - 1 );
		redo.Add( new Step( text, step.Name, step.Group ) );
		text = step.Before;
		groupOpen = false;
		Changed?.Invoke();
	}

	/// <summary>Redo the last step undone.</summary>
	public void Redo()
	{
		if ( redo.Count == 0 ) return;
		var step = redo[^1];
		redo.RemoveAt( redo.Count - 1 );
		undo.Add( new Step( text, step.Name, step.Group ) );
		text = step.Before;
		groupOpen = false;
		Changed?.Invoke();
	}

	/// <summary>Go back to what was loaded or last saved, as a step that can be undone.</summary>
	public void Revert() => Apply( VmatText.Parse( savedText ), "Revert", null );

	void Apply( VmatText next, string name, string group )
	{
		if ( next.Text == text.Text ) return;

		// The same group's next edit, while its step is open, keeps the step's starting text
		var merge = group is not null && groupOpen && undo.Count > 0 && undo[^1].Group == group;
		if ( !merge ) undo.Add( new Step( text, name, group ) );
		redo.Clear();
		groupOpen = group is not null;
		text = next;
		Changed?.Invoke();
	}
}
