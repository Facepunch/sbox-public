using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

public static partial class MaterialEditorDescription
{
	/// <summary>
	/// The <c>feature</c> and <c>rule</c> records of a text of FEATURES lines, as the material editor lists a shader's
	/// features and their rules: one <c>feature</c> record per <c>Feature( F_X, 0..N ... )</c> (its range, group, value
	/// names, and whether <c>FeatureUpgrade</c> hides it and seeds new materials with a value), then one <c>rule</c> record per
	/// <c>FeatureRule</c> naming its declared features (<c>F_A=-1</c> for any value but 0, <c>F_A=2</c> for one value) and
	/// its message. Read as vfx read a <c>.shader</c>'s FEATURES block; the records are the ones it described them in.
	/// </summary>
	public static string DescribeFeatures( string featureLines )
	{
		var features = new List<FeatureRecord>();
		var text = new StringBuilder();
		foreach ( var statement in Statements( featureLines ?? "" ) )
		{
			if ( FeatureUpgradeLine().Match( statement ) is { Success: true } upgrade )
			{
				var feature = features.Find( f => string.Equals( f.Name, upgrade.Groups["name"].Value, StringComparison.OrdinalIgnoreCase ) );
				if ( feature is null ) continue;
				feature.Hidden = true;
				feature.NewDefault = int.Parse( upgrade.Groups["value"].Value, CultureInfo.InvariantCulture );
			}
			else if ( FeatureLine().Match( statement ) is { Success: true } declared && features.TrueForAll( f => !string.Equals( f.Name, declared.Groups["name"].Value, StringComparison.OrdinalIgnoreCase ) ) )
			{
				features.Add( Feature( declared ) );
			}
		}

		foreach ( var f in features )
			text.Append( CultureInfo.InvariantCulture, $"feature\t{f.Name}\tmin={f.Min}\tmax={f.Max}\tgroup={f.Group}\tstrings={string.Join( "|", f.Strings )}\thidden={(f.Hidden ? 1 : 0)}\tnewdefault={f.NewDefault}\n" );

		foreach ( var statement in Statements( featureLines ?? "" ) )
		{
			if ( RuleLine().Match( statement ) is not { Success: true } rule ) continue;
			var count = rule.Groups["count"].Success ? rule.Groups["count"].Value : "1";
			text.Append( "rule\t" ).Append( rule.Groups["kind"].Value ).Append( count );
			foreach ( var argument in rule.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries ) )
			{
				var equals = argument.IndexOf( "==", StringComparison.Ordinal );
				var name = equals < 0 ? argument : argument[..equals].Trim();
				var feature = features.Find( f => string.Equals( f.Name, name, StringComparison.OrdinalIgnoreCase ) );
				if ( feature is null ) continue;
				var value = equals < 0 ? -1 : int.Parse( argument[(equals + 2)..].Trim(), CultureInfo.InvariantCulture );
				text.Append( ' ' ).Append( feature.Name ).Append( '=' ).Append( value.ToString( CultureInfo.InvariantCulture ) );
			}

			text.Append( "\tmessage=" ).Append( rule.Groups["message"].Value ).Append( '\n' );
		}

		return text.ToString();
	}

	sealed class FeatureRecord
	{
		public string Name;
		public int Min;
		public int Max;
		public string Group = "";
		public List<string> Strings = [];
		public bool Hidden;
		public int NewDefault = -1;
	}

	/// <summary>A <c>Feature( F_X, 0..N ( 0 = "A", 1 = "B" ), "Group" )</c> declaration's record.</summary>
	static FeatureRecord Feature( Match declared )
	{
		var feature = new FeatureRecord
		{
			Name = declared.Groups["name"].Value,
			Min = int.Parse( declared.Groups["min"].Value, CultureInfo.InvariantCulture ),
			Max = int.Parse( declared.Groups["max"].Value, CultureInfo.InvariantCulture ),
		};

		// Value names in brackets straight after the range (vfx forgives a missing closing bracket), then the group: the first
		// quoted text that isn't a value's name
		var rest = declared.Groups["rest"].Value;
		var named = new HashSet<int>();
		var trimmed = rest.TrimStart();
		if ( trimmed.StartsWith( '(' ) )
		{
			foreach ( Match value in ValueName().Matches( trimmed ) )
			{
				feature.Strings.Add( value.Groups["text"].Value );
				named.Add( rest.Length - trimmed.Length + value.Groups["text"].Index - 1 );
			}
		}

		foreach ( Match quoted in Quoted().Matches( rest ) )
		{
			if ( named.Contains( quoted.Index ) ) continue;
			feature.Group = quoted.Groups["text"].Value;
			break;
		}

		return feature;
	}

	/// <summary>The statements of FEATURES lines, comments dropped: each line, or each part of one ended by <c>;</c>.</summary>
	static IEnumerable<string> Statements( string lines )
	{
		foreach ( var raw in lines.Replace( "\r", "" ).Split( '\n' ) )
		{
			var line = raw;
			var comment = CommentStart( line );
			if ( comment >= 0 ) line = line[..comment];
			foreach ( var part in line.Split( ';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries ) ) yield return part;
		}
	}

	/// <summary>Where a line's <c>//</c> comment starts, outside quoted text; -1 for none.</summary>
	static int CommentStart( string line )
	{
		var quoted = false;
		for ( int i = 0; i + 1 < line.Length; i++ )
		{
			if ( line[i] == '"' ) quoted = !quoted;
			else if ( !quoted && line[i] == '/' && line[i + 1] == '/' ) return i;
		}

		return -1;
	}

	[GeneratedRegex( @"^Feature\s*\(\s*(?<name>F_\w+)\s*,\s*(?<min>\d+)\s*\.\.\s*(?<max>\d+)(?<rest>.*)$" )]
	private static partial Regex FeatureLine();

	[GeneratedRegex( @"^FeatureUpgrade\s*\(\s*(?<name>F_\w+)\s*,\s*(?<value>-?\d+)" )]
	private static partial Regex FeatureUpgradeLine();

	[GeneratedRegex( @"^FeatureRule\s*\(\s*(?<kind>Allow|Requires|ChildOf)(?<count>\d+)?\s*\((?<args>[^()]*)\)\s*(?:,\s*""(?<message>[^""]*)"")?" )]
	private static partial Regex RuleLine();

	[GeneratedRegex( @"\d+\s*=\s*""(?<text>[^""]*)""" )]
	private static partial Regex ValueName();

	[GeneratedRegex( @"""(?<text>[^""]*)""" )]
	private static partial Regex Quoted();
}
