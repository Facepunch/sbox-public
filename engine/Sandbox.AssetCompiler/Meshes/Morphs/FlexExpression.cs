using System.Globalization;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>What an instruction of a flex rule does. The engine runs them on a stack.</summary>
enum FlexOperator
{
	CONST = 1,
	/// <summary>The value of a controller.</summary>
	FETCH1 = 2,
	/// <summary>The weight of a morph target that was worked out before.</summary>
	FETCH2 = 3,
	ADD = 4,
	SUB = 5,
	MUL = 6,
	DIV = 7,
	NEG = 8,
	EXP = 9,
	MAX = 13,
	MIN = 14,
	NWAY = 17,
	SQRT = 22,
	REMAPVALCLAMPED = 23,
	SIN = 24,
	COS = 25,
	ABS = 26,
}

/// <param name="Name">The controller or morph target it's about, or null.</param>
/// <param name="Value">What a constant is.</param>
readonly record struct FlexInstruction( FlexOperator Operator, string Name = null, float Value = 0 );

/// <summary>
/// Reads how far a morph target moves for what the controllers are set to: sums of controllers, numbers, other targets
/// ("%name") and a few functions.
/// </summary>
ref struct FlexExpression
{
	const int MostInstructions = 512;
	const int MostNesting = 64;

	static readonly (string Name, FlexOperator Operator, int Arguments)[] functions =
	[
		("min", FlexOperator.MIN, 2),
		("max", FlexOperator.MAX, 2),
		("exp", FlexOperator.EXP, 1),
		("sqrt", FlexOperator.SQRT, 1),
		("sin", FlexOperator.SIN, 1),
		("cos", FlexOperator.COS, 1),
		("abs", FlexOperator.ABS, 1),
		("RemapValClamped", FlexOperator.REMAPVALCLAMPED, 5),
		("NWay", FlexOperator.NWAY, 6),
	];

	readonly string text;
	readonly List<FlexInstruction> instructions = [];
	int at;
	int nesting;

	FlexExpression( string text ) => this.text = text;

	/// <exception cref="CompileException">It isn't one.</exception>
	public static List<FlexInstruction> Parse( string text )
	{
		var expression = new FlexExpression( text );
		expression.Sum();
		expression.SkipSpace();
		if ( expression.at < text.Length ) throw expression.Error( $"\"{text[expression.at]}\" isn't expected" );
		return expression.instructions;
	}

	readonly CompileException Error( string problem ) => new( $"{problem} at character {at + 1} of \"{text}\"" );

	void Add( FlexInstruction instruction )
	{
		if ( instructions.Count == MostInstructions ) throw Error( $"It has more than {MostInstructions} steps" );
		instructions.Add( instruction );
	}

	void Sum()
	{
		if ( ++nesting > MostNesting ) throw Error( "There are too many brackets inside each other" );
		Product();
		while ( Next( '+', '-' ) is { } sign )
		{
			Product();
			Add( new( sign == '+' ? FlexOperator.ADD : FlexOperator.SUB ) );
		}
		nesting--;
	}

	void Product()
	{
		Signed();
		while ( Next( '*', '/' ) is { } sign )
		{
			Signed();
			Add( new( sign == '*' ? FlexOperator.MUL : FlexOperator.DIV ) );
		}
	}

	void Signed()
	{
		var sign = Next( '+', '-' );
		if ( sign == '-' && at < text.Length && IsNumber( text[at] ) ) Add( new( FlexOperator.CONST, Value: -Number() ) );
		else
		{
			Element();
			if ( sign == '-' ) Add( new( FlexOperator.NEG ) );
		}
	}

	void Element()
	{
		SkipSpace();
		if ( at == text.Length ) throw Error( "Something is missing" );

		if ( Next( '(' ) is not null )
		{
			Sum();
			Expect( ')' );
		}
		else if ( Next( '%' ) is not null ) Add( new( FlexOperator.FETCH2, Name() ) );
		else if ( IsNumber( text[at] ) ) Add( new( FlexOperator.CONST, Value: Number() ) );
		else
		{
			var name = Name();
			if ( Next( '(' ) is not null ) Function( name );
			else Add( new( FlexOperator.FETCH1, name ) );
		}
	}

	void Function( string name )
	{
		var index = Array.FindIndex( functions, x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
		if ( index < 0 ) throw Error( $"There's no function \"{name}\"" );

		var (_, function, expected) = functions[index];
		var first = instructions.Count;
		var arguments = 0;
		do
		{
			Sum();
			arguments++;
		}
		while ( Next( ',' ) is not null );
		Expect( ')' );
		if ( arguments != expected ) throw Error( $"{name} takes {expected} values, not {arguments}" );
		if ( function != FlexOperator.NWAY )
		{
			Add( new( function ) );
			return;
		}

		// The engine reads what the last two are set to itself, so it's which controllers they are that it's given
		if ( instructions.Count != first + expected || instructions[^2].Operator != FlexOperator.FETCH1 || instructions[^1].Operator != FlexOperator.FETCH1 )
			throw Error( $"{name} takes four values and then the names of two controllers" );
		instructions[^2] = instructions[^2] with { Operator = FlexOperator.CONST };
		instructions[^1] = instructions[^1] with { Operator = FlexOperator.NWAY };
	}

	void SkipSpace()
	{
		while ( at < text.Length )
		{
			if ( char.IsWhiteSpace( text[at] ) ) at++;
			else if ( text.AsSpan( at ).StartsWith( "/*" ) ) at = text.IndexOf( "*/", at + 2, StringComparison.Ordinal ) is >= 0 and var end ? end + 2 : text.Length;
			else if ( text.AsSpan( at ).StartsWith( "//" ) ) at = text.IndexOf( '\n', at ) is >= 0 and var line ? line : text.Length;
			else return;
		}
	}

	/// <summary>Goes past one of these if it's next.</summary>
	char? Next( params ReadOnlySpan<char> any )
	{
		SkipSpace();
		return at < text.Length && any.Contains( text[at] ) ? text[at++] : null;
	}

	void Expect( char symbol )
	{
		if ( Next( symbol ) is null ) throw Error( $"\"{symbol}\" is missing" );
	}

	static bool IsNumber( char symbol ) => char.IsAsciiDigit( symbol ) || symbol == '.';

	/// <summary>Names can have hyphens in them, so what's subtracted from one needs a space before it.</summary>
	string Name()
	{
		var start = at;
		while ( at < text.Length && (char.IsAsciiLetterOrDigit( text[at] ) || text[at] is '_' || (text[at] is '-' && at > start)) ) at++;
		if ( at == start || char.IsAsciiDigit( text[start] ) ) throw Error( "A name is missing" );
		return text[start..at];
	}

	float Number()
	{
		var start = at;
		while ( at < text.Length && IsNumber( text[at] ) ) at++;
		if ( at < text.Length && text[at] is 'e' or 'E' )
		{
			var exponent = at + 1 < text.Length && text[at + 1] is '+' or '-' ? at + 2 : at + 1;
			if ( exponent < text.Length && char.IsAsciiDigit( text[exponent] ) )
			{
				at = exponent;
				while ( at < text.Length && char.IsAsciiDigit( text[at] ) ) at++;
			}
		}
		if ( !float.TryParse( text.AsSpan( start, at - start ), NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ) throw Error( "That isn't a number" );
		if ( at < text.Length && text[at] is 'f' or 'F' ) at++;
		return value;
	}
}
