using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Facepunch.InteropGen;

/// <summary>
/// A method exposed across the interop boundary, with its return type, parameters and any [special]
/// markers (new/delete). May carry an inline native body or a hand-written call replacement.
/// </summary>
public class Function
{
	private static readonly Regex Signature = new(
		@"^(?<inline>inline\s+)?(?<static>static\s+)?(?<return>.+?)\s+(?<name>\w+)\((?<args>.*)\)\s*(?<const>const\s*)?(?<semicolon>;)?\s*(?<special>(?:\[(?:new|delete)\]\s*)*)$" );

	internal bool Inline { get; private set; }
	internal string Location { get; set; }

	public bool Native { get; set; }
	public bool Static { get; set; }
	public string Name { get; set; }
	public Arg Return { get; set; } = new ArgVoid();
	public Arg[] Parameters { get; set; } = [];
	public Class Class { get; set; }
	public string MangledName { get; set; }
	public List<string> Special { get; set; } = [];
	public StringBuilder Body { get; set; }

	public bool HasReturn => !Return.IsVoid;

	/// <summary>
	/// If set, the native side emits this hand-written body instead of generating the call.
	/// </summary>
	public string NativeCallReplacement { get; set; }

	internal static Function Parse( string line )
	{
		var match = Signature.Match( line.Split( "//", 2 )[0].Trim() );
		if ( !match.Success )
			return null;

		if ( match.Groups["const"].Success )
			throw new FormatException( "Trailing const has no effect on an interop declaration." );

		bool inline = match.Groups["inline"].Success;
		if ( inline == match.Groups["semicolon"].Success )
			throw new FormatException( "Use a body after an inline signature and a semicolon after an ordinary signature." );

		return new Function
		{
			Inline = inline,
			Native = true,
			Static = match.Groups["static"].Success,
			Name = match.Groups["name"].Value,
			Return = Arg.Parse( match.Groups["return"].Value, ArgRole.Return ),
			Parameters = Arg.ParseMany( match.Groups["args"].Value ),
			Special = Regex.Matches( match.Groups["special"].Value, @"\w+" ).Select( x => x.Value ).ToList()
		};
	}

	internal string GetManagedName()
	{
		return Name == "GetType" ? "GetType_Native" : Name;
	}

	internal List<string> Attributes = [];

	internal void TakeAttributes( List<string> attributes )
	{
		Attributes.AddRange( attributes );
		attributes.Clear();
	}

	internal bool HasAttribute( string name )
	{
		return Attributes.Contains( name, StringComparer.OrdinalIgnoreCase ) || Class.HasAttribute( name );
	}

	/// <summary>
	/// [nogc] adds [SuppressGCTransition] to the function
	/// </summary>
	public bool IsNoGC
	{
		get
		{
			// we or our class are marked with nogc
			bool wantsNoGc = HasAttribute( "nogc" ) || Class.HasAttribute( "nogc" );
			if ( !wantsNoGc )
			{
				return false;
			}

			// can't do it if it's calling back to managed
			return !HasAttribute( "callback" );
		}
	}

	/// <summary>
	/// Give an inherited method its own export name while sharing the resolved signature and body.
	/// </summary>
	public Function Copy() => (Function)MemberwiseClone();
}
