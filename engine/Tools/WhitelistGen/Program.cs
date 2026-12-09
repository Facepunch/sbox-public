using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox;

namespace Sandbox.WhitelistGen;

/// <summary>Prints reviewed candidate entries in the format consumed by <see cref="AccessRules"/>.</summary>
internal static class Program
{
	enum RuleEffect { Allow, Deny, Block, Unblock }

	static int Main( string[] args )
	{
		if ( args.Length < 1 )
		{
			Console.Error.WriteLine( "Usage: WhitelistGen \"<Assembly>/<Pattern>\" [--dll <path>] [--all] [--effect allow|deny|block|unblock] [--baseline <runtimeDir>] [--allowed]" );
			Console.Error.WriteLine( "Outputs candidate rules only; review every entry before adding it to Rules.All." );
			Console.Error.WriteLine( "  --dll     load a specific assembly instead of the runtime directory" );
			Console.Error.WriteLine( "  --all     include non-public types and methods" );
			Console.Error.WriteLine( "  --effect  select the unified rule prefix (default: allow)" );
			Console.Error.WriteLine( "  --baseline  only print members that do not exist in this other runtime directory (new-API audit)" );
			Console.Error.WriteLine( "  --allowed   only print members the current Rules.All already lets through" );
			Console.Error.WriteLine( "Use '*' as the assembly to sweep every managed assembly in the runtime directory." );
			return 1;
		}

		var pattern = args[0];
		string dllOverride = null;
		var includeNonPublic = false;
		var effect = RuleEffect.Allow;
		string baselineDir = null;
		var onlyAllowed = false;

		for ( var i = 1; i < args.Length; i++ )
		{
			switch ( args[i] )
			{
				case "--dll" when i + 1 < args.Length:
					dllOverride = args[++i];
					break;
				case "--all":
					includeNonPublic = true;
					break;
				case "--baseline" when i + 1 < args.Length:
					baselineDir = args[++i];
					break;
				case "--allowed":
					onlyAllowed = true;
					break;
				case "--effect" when i + 1 < args.Length && Enum.TryParse<RuleEffect>( args[i + 1], true, out var parsed ) && Enum.IsDefined( parsed ):
					effect = parsed;
					i++;
					break;
				default:
					Console.Error.WriteLine( $"Unknown or incomplete option: {args[i]}" );
					return 1;
			}
		}

		var slash = pattern.IndexOf( '/' );
		if ( slash <= 0 )
		{
			Console.Error.WriteLine( "Pattern must be '<Assembly>/<Pattern>', e.g. System.Private.CoreLib/System.Memory*" );
			return 1;
		}

		var asmName = pattern.Substring( 0, slash );
		var runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();

		if ( baselineDir != null && !Directory.Exists( baselineDir ) )
		{
			Console.Error.WriteLine( $"Baseline runtime directory not found: {baselineDir}" );
			return 1;
		}

		// Match the full "<Assembly>/<signature>" input pattern.
		var regex = new Regex( "^" + Regex.Escape( pattern ).Replace( "\\*", ".*" ) + "$", RegexOptions.Compiled );

		var current = Collect( runtimeDir, asmName, dllOverride, includeNonPublic, regex );
		if ( current == null )
			return 1;

		HashSet<string> baseline = null;
		if ( baselineDir != null )
		{
			baseline = Collect( baselineDir, asmName, null, includeNonPublic, regex )?.Keys.ToHashSet( StringComparer.Ordinal );
			if ( baseline == null )
				return 1;
		}

		var rules = onlyAllowed ? AccessRules.Instance : null;
		var lines = new SortedSet<string>( StringComparer.Ordinal );

		foreach ( var (match, entry) in current )
		{
			if ( baseline != null && baseline.Contains( match ) )
				continue;

			if ( rules != null )
			{
				var allowed = rules.WholesaleAssembly( entry.Assembly ) || rules.IsAllowed( match );
				if ( !allowed || rules.IsBlocked( entry.Signature ) )
					continue;
			}

			lines.Add( FormatRule( effect, entry.Assembly, entry.Signature ) );
		}

		foreach ( var line in lines )
			Console.WriteLine( $"\t\t\"{line}\"," );

		Console.Error.WriteLine( $"// {lines.Count} candidate {effect.ToString().ToLowerInvariant()} rules matched \"{pattern}\"" );
		return 0;
	}

	/// <summary>
	/// Every visible type and method signature in <paramref name="asmName"/> (or every managed assembly when "*")
	/// under <paramref name="runtimeDir"/>, keyed by the "&lt;Assembly&gt;/&lt;signature&gt;" string AccessWalker matches.
	/// </summary>
	static Dictionary<string, (string Assembly, string Signature)> Collect( string runtimeDir, string asmName, string dllOverride, bool includeNonPublic, Regex regex )
	{
		var targets = new List<string>();
		if ( dllOverride != null )
			targets.Add( Path.GetFullPath( dllOverride ) );
		else if ( asmName == "*" )
			targets.AddRange( Directory.EnumerateFiles( runtimeDir, "*.dll" ).Select( Path.GetFullPath ) );
		else
			targets.Add( Path.GetFullPath( Path.Combine( runtimeDir, asmName + ".dll" ) ) );

		foreach ( var t in targets )
		{
			if ( !File.Exists( t ) )
			{
				Console.Error.WriteLine( $"Assembly not found: {t}" );
				return null;
			}
		}

		// A metadata-only compilation over the whole runtime dir so referenced types (base types, parameter
		// types) resolve; SymbolSignature then produces exactly what AccessWalker matches against.
		var searchDirs = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { runtimeDir };
		foreach ( var t in targets )
			searchDirs.Add( Path.GetDirectoryName( t ) );

		var references = new Dictionary<string, MetadataReference>( StringComparer.OrdinalIgnoreCase );
		foreach ( var dir in searchDirs )
		{
			foreach ( var file in Directory.EnumerateFiles( dir, "*.dll" ) )
			{
				var full = Path.GetFullPath( file );
				if ( references.ContainsKey( full ) )
					continue;

				try { references[full] = MetadataReference.CreateFromFile( full ); }
				catch { /* skip native / non-managed dlls */ }
			}
		}

		var options = new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
			.WithMetadataImportOptions( MetadataImportOptions.All );
		var compilation = CSharpCompilation.Create( "WhitelistGen", references: references.Values, options: options );

		var result = new Dictionary<string, (string, string)>( StringComparer.Ordinal );

		foreach ( var t in targets )
		{
			if ( !references.TryGetValue( t, out var reference ) )
				continue; // native dll

			if ( compilation.GetAssemblyOrModuleSymbol( reference ) is not IAssemblySymbol assembly )
			{
				if ( asmName != "*" )
				{
					Console.Error.WriteLine( $"Could not load '{t}' as a managed assembly." );
					return null;
				}
				continue;
			}

			foreach ( var type in AllTypes( assembly.GlobalNamespace ) )
			{
				if ( !includeNonPublic && !IsVisible( type.DeclaredAccessibility ) )
					continue;

				var prefix = type.ContainingAssembly?.Identity.Name ?? Path.GetFileNameWithoutExtension( t );
				var typeSignature = SymbolSignature.Type( type );
				var typeMatch = $"{prefix}/{typeSignature}";
				if ( regex.IsMatch( typeMatch ) )
					result[typeMatch] = (prefix, typeSignature);

				foreach ( var method in type.GetMembers().OfType<IMethodSymbol>() )
				{
					if ( !includeNonPublic && !IsVisible( method.DeclaredAccessibility ) )
						continue;

					var methodSignature = SymbolSignature.Method( method );
					var methodMatch = $"{prefix}/{methodSignature}";
					if ( regex.IsMatch( methodMatch ) )
						result[methodMatch] = (prefix, methodSignature);
				}
			}
		}

		return result;
	}

	static string FormatRule( RuleEffect effect, string assembly, string signature ) => effect switch
	{
		RuleEffect.Allow => $"{assembly}/{signature}",
		RuleEffect.Deny => $"!{assembly}/{signature}",
		RuleEffect.Block => $"-{signature}",
		RuleEffect.Unblock => $"+{signature}",
		_ => throw new ArgumentOutOfRangeException( nameof( effect ) )
	};

	static IEnumerable<INamedTypeSymbol> AllTypes( INamespaceSymbol ns )
	{
		foreach ( var type in ns.GetTypeMembers() )
			foreach ( var expanded in Expand( type ) )
				yield return expanded;

		foreach ( var child in ns.GetNamespaceMembers() )
			foreach ( var type in AllTypes( child ) )
				yield return type;
	}

	static IEnumerable<INamedTypeSymbol> Expand( INamedTypeSymbol type )
	{
		yield return type;

		foreach ( var nested in type.GetTypeMembers() )
			foreach ( var expanded in Expand( nested ) )
				yield return expanded;
	}

	// Sandboxed code can only reference public (and, for types it derives from, protected) members,
	// so those are the only ones the whitelist ever needs to authorize.
	static bool IsVisible( Accessibility accessibility )
		=> accessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
}
