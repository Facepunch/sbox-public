using System.Numerics;

namespace Sandbox;

[Flags]
internal enum CollisionClassFlags
{
	Solid = 1 << 0,
	Trigger = 1 << 1,
	IgnoresTraces = 1 << 2,
	Static = 1 << 3,
	Dynamic = 1 << 4,
	Keyframed = 1 << 5
}

/// <summary>
/// Everything that decides what a shape collides with and which traces hit it. Shapes that agree on all of it share one.
/// Immutable apart from the bookkeeping, so physics threads can read it.
/// </summary>
internal sealed class CollisionClass
{
	public readonly HashSet<uint> Tags;
	public readonly TagBuffer16 TagBuffer;
	public readonly CollisionClassFlags Flags;

	/// <summary>
	/// The Box3D filter for shapes in this class.
	/// </summary>
	public b3Filter Filter;

	/// <summary>
	/// The category bit, or -1 when every bit was taken.
	/// </summary>
	public int Slot = -1;

	public int ShapeCount;

	public CollisionClass( HashSet<uint> tags, CollisionClassFlags flags )
	{
		Tags = tags;
		Flags = flags;
		foreach ( var tag in tags )
			TagBuffer.AddUnique( tag );
	}

	public bool Has( CollisionClassFlags flag ) => (Flags & flag) != 0;
}

/// <summary>
/// Gives each distinct <see cref="CollisionClass"/> in a world a Box3D category bit, so collision rules and trace filters
/// become masks that Box3D tests itself. Shapes past the last bit share one and are filtered through a callback.
/// </summary>
internal sealed class CollisionClasses( Action refreshFilters )
{
	public const int Capacity = 62;

	public const ulong OverflowBit = 1ul << 62;

	/// <summary>
	/// Queries use this category and every shape accepts it, or a shape that collides with nothing couldn't be traced.
	/// </summary>
	public const ulong QueryBit = 1ul << 63;

	/// <summary>
	/// What native worlds use until they're given rules.
	/// </summary>
	static readonly CollisionRules DefaultRules = CreateDefaultRules();

	readonly Dictionary<CollisionClass, CollisionClass> _classes = new( ClassComparer.Instance );
	readonly CollisionClass[] _slots = new CollisionClass[Capacity];
	readonly Dictionary<uint, ulong> _tagSlots = [];
	readonly ulong[] _ruleTagSlots = new ulong[CollisionTagBits.Capacity];

	ulong _used;
	ulong _triggers;
	ulong _ignoresTraces;
	ulong _static;
	ulong _dynamic;
	ulong _keyframed;

	CollisionRules _rules = DefaultRules;

	public CollisionTagBits TagBits { get; private set; }

	public int Count => _classes.Count;

	/// <summary>
	/// True if some shapes don't have a bit of their own. Never goes back to false.
	/// </summary>
	public bool HasOverflow { get; private set; }

	static CollisionRules CreateDefaultRules()
	{
		// Going through JSON builds the runtime tables
		return Json.Deserialize<CollisionRules>( """
			{
				"Defaults": { "trigger": "Trigger", "ladder": "Ignore", "playerclip": "Ignore" },
				"Pairs": [ { "a": "trigger", "b": "trigger", "r": "Ignore" } ]
			}
			""" );
	}

	public void SetRules( CollisionRules rules )
	{
		_rules = rules;
		TagBits = rules.RuntimeTagBits;

		Array.Clear( _ruleTagSlots );
		foreach ( var (tag, slots) in _tagSlots )
		{
			if ( TagBits.TryGetBit( tag, out var bit ) )
				_ruleTagSlots[bit] = slots;
		}

		for ( var used = _used; used != 0; used &= used - 1 )
		{
			var collisionClass = _slots[BitOperations.TrailingZeroCount( used )];
			collisionClass.Filter = CreateFilter( collisionClass );
		}

		refreshFilters();
	}

	/// <summary>
	/// Find or make the class for a shape. Pass it to <see cref="Release"/> when the shape stops using it.
	/// </summary>
	public CollisionClass Acquire( HashSet<uint> tags, CollisionClassFlags flags )
	{
		var key = new CollisionClass( tags, flags );
		if ( !_classes.TryGetValue( key, out var collisionClass ) )
		{
			collisionClass = key;
			AssignSlot( collisionClass );
			_classes.Add( collisionClass, collisionClass );
		}

		collisionClass.ShapeCount++;
		return collisionClass;
	}

	/// <summary>
	/// Unused classes keep their bit until it's needed, tags that come and go shouldn't touch every other shape.
	/// </summary>
	public void Release( CollisionClass collisionClass ) => collisionClass.ShapeCount--;

	void AssignSlot( CollisionClass collisionClass )
	{
		if ( BitOperations.PopCount( _used ) == Capacity )
			FreeUnusedSlots();

		var slot = BitOperations.TrailingZeroCount( ~_used );
		if ( slot >= Capacity )
		{
			HasOverflow = true;
			collisionClass.Filter = new b3Filter { categoryBits = OverflowBit, maskBits = ulong.MaxValue };
			return;
		}

		var bit = 1ul << slot;
		collisionClass.Slot = slot;
		_slots[slot] = collisionClass;
		_used |= bit;

		if ( collisionClass.Has( CollisionClassFlags.Trigger ) ) _triggers |= bit;
		if ( collisionClass.Has( CollisionClassFlags.IgnoresTraces ) ) _ignoresTraces |= bit;
		if ( collisionClass.Has( CollisionClassFlags.Static ) ) _static |= bit;
		if ( collisionClass.Has( CollisionClassFlags.Dynamic ) ) _dynamic |= bit;
		if ( collisionClass.Has( CollisionClassFlags.Keyframed ) ) _keyframed |= bit;

		foreach ( var tag in collisionClass.Tags )
		{
			var slots = _tagSlots.GetValueOrDefault( tag ) | bit;
			_tagSlots[tag] = slots;
			if ( TagBits is not null && TagBits.TryGetBit( tag, out var ruleBit ) )
				_ruleTagSlots[ruleBit] = slots;
		}

		collisionClass.Filter = CreateFilter( collisionClass );
	}

	void FreeUnusedSlots()
	{
		ulong freed = 0;
		foreach ( var collisionClass in _classes.Values.Where( x => x.ShapeCount == 0 ).ToArray() )
		{
			_classes.Remove( collisionClass );
			if ( collisionClass.Slot >= 0 )
				freed |= 1ul << collisionClass.Slot;
		}

		if ( freed == 0 )
			return;

		_used &= ~freed;
		_triggers &= ~freed;
		_ignoresTraces &= ~freed;
		_static &= ~freed;
		_dynamic &= ~freed;
		_keyframed &= ~freed;

		for ( int i = 0; i < _ruleTagSlots.Length; i++ )
			_ruleTagSlots[i] &= ~freed;

		foreach ( var tag in _tagSlots.Keys.ToArray() )
		{
			if ( (_tagSlots[tag] &= ~freed) == 0 )
				_tagSlots.Remove( tag );
		}

		// Whoever gets the bit next decides whether it collides with us
		for ( var used = _used; used != 0; used &= used - 1 )
			_slots[BitOperations.TrailingZeroCount( used )].Filter.maskBits |= freed;

		refreshFilters();
	}

	/// <summary>
	/// Box3D needs both shapes to accept each other. A class accepts every bit that isn't in use yet, so the class that
	/// takes it can decide for both without touching existing shapes.
	/// </summary>
	b3Filter CreateFilter( CollisionClass collisionClass )
	{
		var mask = ulong.MaxValue;
		for ( var used = _used; used != 0; used &= used - 1 )
		{
			var slot = BitOperations.TrailingZeroCount( used );
			if ( !ShouldCollide( collisionClass, _slots[slot] ) )
				mask &= ~(1ul << slot);
		}

		return new b3Filter { categoryBits = 1ul << collisionClass.Slot, maskBits = mask };
	}

	/// <summary>
	/// The same decision as CPhysicsWorld::ShouldCollide. Thread-safe.
	/// </summary>
	public bool ShouldCollide( CollisionClass a, CollisionClass b )
	{
		var isTrigger = a.Has( CollisionClassFlags.Trigger ) || b.Has( CollisionClassFlags.Trigger );
		if ( isTrigger && a.Has( CollisionClassFlags.Static ) && b.Has( CollisionClassFlags.Static ) )
			return false;

		var rule = _rules.GetCollisionRule( a.Tags, b.Tags );
		if ( rule == CollisionRules.Result.Ignore )
			return false;

		if ( !a.Has( CollisionClassFlags.Solid ) || !b.Has( CollisionClassFlags.Solid ) )
			rule = CollisionRules.Result.Trigger;

		return rule == (isTrigger ? CollisionRules.Result.Trigger : CollisionRules.Result.Collide);
	}

	/// <summary>
	/// The category bits of every class a trace can hit. Overflowing shapes still need <see cref="ShouldHit"/>.
	/// </summary>
	public unsafe ulong GetQueryMask( in PhysicsTrace.Request request )
	{
		var mask = _used & ~_ignoresTraces;

		if ( request.TriggerFilter == 0 ) mask &= ~_triggers;
		else if ( request.TriggerFilter > 1 ) mask &= _triggers;

		if ( (request.ObjectSetMask & 1) != 0 ) mask &= ~_static;
		if ( (request.ObjectSetMask & 2) != 0 ) mask &= ~_dynamic;
		if ( (request.ObjectSetMask & 4) != 0 ) mask &= ~_keyframed;

		for ( int i = 0; i < PhysicsTrace.Request.NumTagFields && request.TagRequire[i] != 0; i++ )
			mask &= _tagSlots.GetValueOrDefault( request.TagRequire[i] );

		if ( request.TagAny[0] != 0 || request.RuleAnyMask != 0 )
		{
			ulong any = 0;
			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields && request.TagAny[i] != 0; i++ )
				any |= _tagSlots.GetValueOrDefault( request.TagAny[i] );
			for ( var bits = request.RuleAnyMask; bits != 0; bits &= bits - 1 )
				any |= _ruleTagSlots[BitOperations.TrailingZeroCount( bits )];
			mask &= any;
		}

		for ( int i = 0; i < PhysicsTrace.Request.NumTagFields && request.TagExclude[i] != 0; i++ )
			mask &= ~_tagSlots.GetValueOrDefault( request.TagExclude[i] );
		for ( var bits = request.RuleExcludeMask; bits != 0; bits &= bits - 1 )
			mask &= ~_ruleTagSlots[BitOperations.TrailingZeroCount( bits )];

		return HasOverflow ? mask | OverflowBit : mask;
	}

	/// <summary>
	/// <see cref="GetQueryMask"/> for one class, used for shapes without a bit of their own.
	/// </summary>
	public unsafe bool ShouldHit( CollisionClass collisionClass, in PhysicsTrace.Request request )
	{
		if ( collisionClass.Has( CollisionClassFlags.IgnoresTraces ) ) return false;

		var isTrigger = collisionClass.Has( CollisionClassFlags.Trigger );
		if ( request.TriggerFilter == 0 && isTrigger ) return false;
		if ( request.TriggerFilter > 1 && !isTrigger ) return false;

		if ( (request.ObjectSetMask & 1) != 0 && collisionClass.Has( CollisionClassFlags.Static ) ) return false;
		if ( (request.ObjectSetMask & 2) != 0 && collisionClass.Has( CollisionClassFlags.Dynamic ) ) return false;
		if ( (request.ObjectSetMask & 4) != 0 && collisionClass.Has( CollisionClassFlags.Keyframed ) ) return false;

		var tags = collisionClass.Tags;
		for ( int i = 0; i < PhysicsTrace.Request.NumTagFields && request.TagRequire[i] != 0; i++ )
		{
			if ( !tags.Contains( request.TagRequire[i] ) ) return false;
		}

		var ruleTags = TagBits?.GetMask( tags ) ?? 0;
		if ( request.TagAny[0] != 0 || request.RuleAnyMask != 0 )
		{
			var any = (ruleTags & request.RuleAnyMask) != 0;
			for ( int i = 0; !any && i < PhysicsTrace.Request.NumTagFields && request.TagAny[i] != 0; i++ )
				any = tags.Contains( request.TagAny[i] );
			if ( !any ) return false;
		}

		if ( (ruleTags & request.RuleExcludeMask) != 0 ) return false;
		for ( int i = 0; i < PhysicsTrace.Request.NumTagFields && request.TagExclude[i] != 0; i++ )
		{
			if ( tags.Contains( request.TagExclude[i] ) ) return false;
		}

		return true;
	}

	sealed class ClassComparer : IEqualityComparer<CollisionClass>
	{
		public static readonly ClassComparer Instance = new();

		public bool Equals( CollisionClass a, CollisionClass b ) => a.Flags == b.Flags && a.Tags.SetEquals( b.Tags );

		public int GetHashCode( CollisionClass collisionClass )
		{
			var hash = (uint)collisionClass.Flags;
			foreach ( var tag in collisionClass.Tags )
				hash += tag * 0x9E3779B1;
			return (int)hash;
		}
	}
}
