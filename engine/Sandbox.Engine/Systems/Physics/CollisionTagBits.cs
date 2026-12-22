using System.Text.Json.Nodes;

namespace Sandbox.Physics;

/// <summary>
/// Gives each tag named in the collision rules a bit, so rule-driven traces filter on masks
/// instead of the 8-entry tag lists. Native shapes get the same bits from the "RuleTags" array
/// sent with the rules (CPhysicsFilter::AddRulesFromJson).
/// </summary>
internal sealed class CollisionTagBits
{
	/// <summary>
	/// Matches SBOX_MAX_RULE_TAGS. Tags past this use the tag lists.
	/// </summary>
	public const int Capacity = 64;

	static bool _warnedOverflow;

	readonly Dictionary<uint, int> _bits;
	readonly uint[] _tokens;

	public CollisionTagBits( IReadOnlyCollection<StringToken> tags )
	{
		if ( tags.Count > Capacity && !_warnedOverflow )
		{
			_warnedOverflow = true;
			Log.Warning( $"Collision rules name {tags.Count} tags, traces filter the first {Capacity} by mask and the rest by tag list (8 max)" );
		}

		var count = Math.Min( tags.Count, Capacity );
		_bits = new Dictionary<uint, int>( count );
		_tokens = new uint[count];

		foreach ( var tag in tags )
		{
			if ( _bits.Count >= count ) break;
			if ( !_bits.TryAdd( tag.Value, _bits.Count ) ) continue;
			_tokens[_bits.Count - 1] = tag.Value;
		}
	}

	public bool TryGetBit( uint token, out int bit ) => _bits.TryGetValue( token, out bit );

	/// <summary>
	/// Tag token for a bit
	/// </summary>
	public uint GetToken( int bit ) => _tokens[bit];

	/// <summary>
	/// The rule tag bits of a tag set
	/// </summary>
	public ulong GetMask( IReadOnlySet<uint> tokens )
	{
		ulong mask = 0;

		if ( tokens is HashSet<uint> set )
		{
			foreach ( var token in set )
			{
				if ( _bits.TryGetValue( token, out var bit ) ) mask |= 1ul << bit;
			}

			return mask;
		}

		foreach ( var token in tokens )
		{
			if ( _bits.TryGetValue( token, out var bit ) ) mask |= 1ul << bit;
		}

		return mask;
	}

	/// <summary>
	/// The bit for a single token, or 0
	/// </summary>
	public ulong GetMask( uint token ) => _bits.TryGetValue( token, out var bit ) ? 1ul << bit : 0;

	/// <summary>
	/// Tokens in bit order, for CPhysicsFilter
	/// </summary>
	public JsonArray ToJson()
	{
		var array = new JsonArray();
		foreach ( var token in _tokens ) array.Add( token );
		return array;
	}
}
