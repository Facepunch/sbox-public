using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// A surface's material as game code's typed class is generated from it: what the engine writes from a surface's
/// reflection (<c>MaterialClassWriter.Describe</c>) and puts in the code archive as a <c>.surface</c> file, and what
/// Sandbox.Generator's <c>SurfaceClassWriter</c> reads back (it compiles this file in), so the text has one writer and one
/// reader. Tab-separated lines: the header, <c>type</c> (the struct's name: the class's), <c>shader</c> (what its
/// materials name), <c>file</c>, then a <c>field</c> line per field: its name (the property's), the name
/// <c>Material.Set</c> takes for it, kind (<c>float</c>, <c>int</c>, <c>uint</c>, <c>bool</c>, <c>texture</c>),
/// components, default values, group, range and whether it's sRGB. Lines this doesn't know are skipped, so a later
/// writer can add some.
/// </summary>
internal sealed class SurfaceDescription
{
	/// <summary>The first line, with the format's version.</summary>
	public const string Header = "sbox-surface\t1";

	/// <summary>The struct's name.</summary>
	public string Type { get; set; }

	/// <summary>What its materials name (<c>shaders/rock.shader</c>).</summary>
	public string Shader { get; set; }

	/// <summary>The file it was written from (<c>rock.shader</c>).</summary>
	public string File { get; set; }

	/// <summary>Its fields, in order.</summary>
	public List<SurfaceDescriptionField> Fields { get; } = new List<SurfaceDescriptionField>();

	/// <summary>The description as text.</summary>
	public string Write()
	{
		var s = new StringBuilder();
		s.Append( Header ).Append( '\n' );
		s.Append( "type\t" ).Append( Clean( Type ) ).Append( '\n' );
		s.Append( "shader\t" ).Append( Clean( Shader ) ).Append( '\n' );
		s.Append( "file\t" ).Append( Clean( File ) ).Append( '\n' );
		foreach ( var field in Fields )
		{
			s.Append( "field\t" ).Append( Clean( field.Name ) )
				.Append( '\t' ).Append( Clean( field.SetName ) )
				.Append( '\t' ).Append( Clean( field.Kind ) )
				.Append( '\t' ).Append( field.Components.ToString( CultureInfo.InvariantCulture ) )
				.Append( '\t' ).Append( field.Default is null ? "" : string.Join( ",", Array.ConvertAll( field.Default, Number ) ) )
				.Append( '\t' ).Append( Clean( field.Group ) )
				.Append( '\t' ).Append( field.Min is { } min ? Number( min ) : "" )
				.Append( '\t' ).Append( field.Max is { } max ? Number( max ) : "" )
				.Append( '\t' ).Append( field.Srgb ? "srgb" : "" )
				.Append( '\n' );
		}

		return s.ToString();
	}

	/// <summary>
	/// The description in <paramref name="text"/>; null when it isn't one this reads (no text, or another version). A
	/// <c>field</c> line too short, or whose components aren't a number, is left out; a number that isn't one reads as none.
	/// </summary>
	public static SurfaceDescription Read( string text )
	{
		if ( text is null ) return null;
		var lines = text.Replace( "\r", "" ).Split( '\n' );
		if ( lines.Length == 0 || lines[0] != Header ) return null;

		var description = new SurfaceDescription();
		for ( int i = 1; i < lines.Length; i++ )
		{
			var parts = lines[i].Split( '\t' );
			switch ( parts[0] )
			{
				case "type" when parts.Length > 1: description.Type = parts[1]; break;
				case "shader" when parts.Length > 1: description.Shader = parts[1]; break;
				case "file" when parts.Length > 1: description.File = parts[1]; break;
				case "field" when parts.Length >= 10:
					if ( !int.TryParse( parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var components ) ) continue;
					description.Fields.Add( new SurfaceDescriptionField
					{
						Name = parts[1],
						SetName = parts[2],
						Kind = parts[3],
						Components = components,
						Default = parts[5].Length == 0 ? null : Array.ConvertAll( parts[5].Split( ',' ), v => Parse( v ) ?? 0 ),
						Group = parts[6],
						Min = Parse( parts[7] ),
						Max = Parse( parts[8] ),
						Srgb = parts[9] == "srgb",
					} );
					break;
			}
		}

		return description;
	}

	/// <summary>A finite number in invariant form, or null.</summary>
	static float? Parse( string text ) =>
		float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f ) && !float.IsNaN( f ) && !float.IsInfinity( f ) ? f : null;

	static string Number( float value ) => value.ToString( "R", CultureInfo.InvariantCulture );

	/// <summary>Text on one line of one column: tabs and line breaks as spaces.</summary>
	static string Clean( string text ) => (text ?? "").Replace( '\t', ' ' ).Replace( '\r', ' ' ).Replace( '\n', ' ' );
}

/// <summary>A field of a <see cref="SurfaceDescription"/>.</summary>
internal sealed class SurfaceDescriptionField
{
	/// <summary>The field's name: the property's.</summary>
	public string Name { get; set; }

	/// <summary>The name <c>Material.Set</c> takes for it: its <c>[Source]</c>, else its name.</summary>
	public string SetName { get; set; }

	/// <summary><c>float</c>, <c>int</c>, <c>uint</c>, <c>bool</c> or <c>texture</c>.</summary>
	public string Kind { get; set; }

	/// <summary>How many components it has.</summary>
	public int Components { get; set; }

	/// <summary>Its default values, or null (a texture has none).</summary>
	public float[] Default { get; set; }

	/// <summary>Its group in the material editor, or empty.</summary>
	public string Group { get; set; }

	/// <summary>Its range, where it has one.</summary>
	public float? Min { get; set; }

	/// <inheritdoc cref="Min"/>
	public float? Max { get; set; }

	/// <summary>Whether it's an sRGB texture.</summary>
	public bool Srgb { get; set; }
}
