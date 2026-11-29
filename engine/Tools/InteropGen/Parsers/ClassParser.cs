using System.Text.RegularExpressions;

namespace Facepunch.InteropGen.Parsers;

/// <summary>
/// Parses the body of a class: its functions, inline functions (pushing a <see cref="BodyParser"/>),
/// variables and attributes, until the closing brace.
/// </summary>
internal class ClassParser : BaseParser
{
	private readonly Class Class;

	public ClassParser( Definition definition, Class c )
	{
		this.definition = definition;
		Class = c;
	}

	public override void ParseLine( string line )
	{
		string trimmedLine = line.Trim();

		if ( trimmedLine == "{" )
		{
			return;
		}

		if ( trimmedLine == "}" )
		{
			Finished = true;
			return;
		}

		Function func = Function.Parse( line );
		if ( func != null )
		{
			func.Class = Class;
			func.Location = Location;
			func.TakeAttributes( Attributes );
			Class.Functions.Add( func );

			if ( func.Inline )
				subParser.Push( new BodyParser( definition, func ) );
			return;
		}

		Variable var = Variable.Parse( line );
		if ( var != null )
		{
			var.Location = Location;
			var.TakeAttributes( Attributes );
			Class.Variables.Add( var );
			return;
		}

		Match attribute = AttributeRegex.Match( trimmedLine );
		if ( attribute.Success )
		{
			Attributes.Add( attribute.Groups[1].Value );
			return;
		}

		base.ParseLine( line );
	}
}
