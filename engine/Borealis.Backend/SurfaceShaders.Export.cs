using Borealis.Slang;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Borealis.Backend;

public sealed partial class SurfaceShaders
{
	/// <summary>Bakes material rules and attributes while shader source and its includes are available.</summary>
	internal static CompiledShader ExportPrecompiled( CompiledShader compiled, string source, IReadOnlyList<string> includeFolders = null, PassModule module = null )
	{
		module ??= PassModule.Read( source, includeFolders ?? [Path.GetDirectoryName( source )] );
		var shaderCount = compiled.Material?.Fields.Select( f => f.ShaderNames?.Count ?? 0 ).DefaultIfEmpty().Max() ?? 0;
		var rules = Enumerable.Range( 0, Math.Max( 1, shaderCount ) ).Select( i => FeatureRuleCompiler.Read( module, i ) ).ToArray();
		var names = AttributeFeatures( module );
		var bounds = names.Select( name =>
		{
			if ( module.Features.FirstOrDefault( f => f.Name == name ) is { } feature ) return (feature.Min, feature.Max);
			if ( compiled.Material?.Fields.FirstOrDefault( f => f.Source == name ) is { } field ) return ((int)(field.Min ?? 0), (int)(field.Max ?? 1));
			return (0, 1);
		} ).ToArray();
		long count = 1;
		foreach ( var (min, max) in bounds ) count = checked(count * ((long)max - min + 1));
		if ( count > 65536 ) throw new InvalidDataException( $"{source}: material attributes need {count} feature combinations; split their conditions before cooking." );
		var attributes = new IReadOnlyDictionary<string, bool>[count];
		for ( var index = 0; index < attributes.Length; index++ )
		{
			var values = new Dictionary<string, int>( StringComparer.Ordinal );
			var remaining = index;
			for ( var i = names.Length - 1; i >= 0; i-- )
			{
				values[names[i]] = bounds[i].Item1 + remaining % (bounds[i].Item2 - bounds[i].Item1 + 1);
				remaining /= bounds[i].Item2 - bounds[i].Item1 + 1;
			}
			var resolved = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
			foreach ( var (name, kind, value) in MaterialInputs.ReadAttributes( module, values, applyRules: false ) )
				if ( kind == "Bool" && value is [var first, ..] ) resolved.TryAdd( name, first != 0 );
			attributes[index] = resolved;
		}
		return new CompiledShader
		{
			Name = compiled.Name,
			Tier = compiled.Tier,
			Path = compiled.Path,
			Material = compiled.Material,
			Passes = compiled.Passes,
			Hooks = compiled.Hooks,
			GpuDrivenError = compiled.GpuDrivenError,
			Dependencies = compiled.Dependencies,
			Generated = compiled.Generated,
			FromCache = compiled.FromCache,
			Offline = compiled.Offline,
			Milliseconds = compiled.Milliseconds,
			Metadata = new SurfaceMaterialMetadata { Rules = rules, Features = names, Minimum = bounds.Select( b => b.Item1 ).ToArray(), Maximum = bounds.Select( b => b.Item2 ).ToArray(), Attributes = attributes }
		};
	}

	// Follow only names that can affect BoolAttribute statements. Shader bodies can use dozens of unrelated features.
	static string[] AttributeFeatures( PassModule module )
	{
		var files = module.IncludesNow().Prepend( (module.Path, module.Text) ).ToDictionary( f => f.Path, f => f.Text, StringComparer.OrdinalIgnoreCase );
		var dependencies = new Dictionary<string, HashSet<string>>( StringComparer.Ordinal );
		var needed = new HashSet<string>( StringComparer.Ordinal );
		var visiting = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		IEnumerable<string> Names( string text ) => Regex.Matches( text, @"\b[A-Za-z_]\w*" ).Select( m => m.Value );
		void Add( string name, IEnumerable<string> values )
		{
			if ( !dependencies.TryGetValue( name, out var named ) ) dependencies[name] = named = new( StringComparer.Ordinal );
			named.UnionWith( values );
		}
		void Scan( string path, IEnumerable<string> inherited )
		{
			if ( !visiting.Add( path ) ) return;
			var conditions = new Stack<HashSet<string>>();
			conditions.Push( new( inherited, StringComparer.Ordinal ) );
			var text = Regex.Replace( files[path], @"/\*.*?\*/|//[^\r\n]*", "", RegexOptions.Singleline );
			text = Regex.Replace( text, @"(?m)^(?![ \t]*#)[^\r\n]*\bBoolAttribute\s*\([^;]*;", m => m.Value.Replace( '\n', ' ' ).Replace( '\r', ' ' ), RegexOptions.Singleline );
			text = text.Replace( "\\\r\n", " " ).Replace( "\\\n", " " );
			foreach ( var line in text.Split( '\n' ) )
			{
				var code = line.Trim();
				var directive = Regex.Match( code, @"^#\s*(?<kind>if|ifdef|ifndef|elif|else|endif|define|include)\b(?<value>.*)" );
				var active = conditions.SelectMany( c => c ).ToArray();
				if ( directive.Success )
				{
					var kind = directive.Groups["kind"].Value;
					var value = directive.Groups["value"].Value.Trim();
					if ( kind is "if" or "ifdef" or "ifndef" ) conditions.Push( new( Names( value ), StringComparer.Ordinal ) );
					else if ( kind == "elif" ) conditions.Peek().UnionWith( Names( value ) );
					else if ( kind == "endif" && conditions.Count > 1 ) conditions.Pop();
					else if ( kind == "define" && Regex.Match( value, @"^(?<name>[A-Za-z_]\w*)(?<body>.*)" ) is { Success: true } define )
						Add( define.Groups["name"].Value, Names( define.Groups["body"].Value ).Concat( active ) );
					else if ( kind == "include" )
					{
						var include = value.Trim( '"', '<', '>' ).Replace( '\\', '/' );
						foreach ( var found in files.Keys.Where( f => f.Replace( '\\', '/' ).EndsWith( "/" + include, StringComparison.OrdinalIgnoreCase ) ).ToArray() ) Scan( found, active );
					}
				}
				foreach ( Match combo in Regex.Matches( code, @"\bStaticCombo\s*\(\s*(?<name>\w+)\s*,\s*(?<feature>\w+)" ) )
					Add( combo.Groups["name"].Value, [combo.Groups["feature"].Value] );
				if ( !directive.Success && Regex.IsMatch( code, @"\bBoolAttribute\s*\(" ) ) needed.UnionWith( Names( code ).Concat( active ) );
			}
			visiting.Remove( path );
		}
		Scan( module.Path, [] );
		for ( var changed = true; changed; )
		{
			changed = false;
			foreach ( var name in needed.ToArray() )
				if ( dependencies.TryGetValue( name, out var values ) ) foreach ( var value in values ) changed |= needed.Add( value );
		}
		return needed.Where( n => n.StartsWith( "F_", StringComparison.Ordinal ) ).Order( StringComparer.Ordinal ).ToArray();
	}
}
