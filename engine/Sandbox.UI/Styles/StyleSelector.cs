using System.Runtime.CompilerServices;

namespace Sandbox.UI;

/// <summary>
/// 64-bit Bloom mask helpers for fast ancestor rejection during CSS selector matching.
/// </summary>
internal static class StyleBloom
{
	const ulong ElementSalt = 0x9E3779B97F4A7C15UL;
	const ulong IdSalt = 0xBF58476D1CE4E5B9UL;
	const ulong ClassSalt = 0x94D049BB133111EBUL;

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static ulong MixBits( int hash, ulong salt )
	{
		ulong h = (uint)hash ^ salt;
		h ^= h >> 30;
		h *= 0xBF58476D1CE4E5B9UL;
		h ^= h >> 27;
		h *= 0x94D049BB133111EBUL;
		h ^= h >> 31;

		int b1 = (int)(h & 63UL);
		int b2 = (int)((h >> 6) & 63UL);
		return (1UL << b1) | (1UL << b2);
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public static ulong ElementBit( string element )
		=> MixBits( string.GetHashCode( element, StringComparison.Ordinal ), ElementSalt );

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public static ulong IdBit( string id )
		=> MixBits( string.GetHashCode( id, StringComparison.OrdinalIgnoreCase ), IdSalt );

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public static ulong ClassBit( string cls )
		=> MixBits( string.GetHashCode( cls, StringComparison.OrdinalIgnoreCase ), ClassSalt );
}

/// <summary>
/// A CSS selector like "Panel.button.red:hover .text"
/// </summary>
[SkipHotload]
public sealed class StyleSelector
{
	const PseudoClass DerivedFlags = PseudoClass.Disabled | PseudoClass.Enabled | PseudoClass.Checked | PseudoClass.Root | PseudoClass.FocusWithin;

	public StyleBlock Block;

	public string AsString;
	public string[] Classes { get; private set; }

	public string Element;

	/// <summary>
	/// The Id selector - minus the #
	/// https://developer.mozilla.org/en-US/docs/Web/CSS/ID_selectors
	/// </summary>
	public string Id { get; set; }
	public PseudoClass Flags;

	/// <summary>
	/// Descendant combinator
	/// A B
	/// Child combinator
	/// A > B
	/// Adjacent sibling combinator
	/// A + B
	/// General sibling combinator
	/// A ~B
	/// </summary>
	public StyleSelector Parent;

	/// <summary>
	/// What this must not match, one for each :not() on it. It has to fail them all.
	/// </summary>
	public List<StyleSelector> Not;
	public bool ImmediateParent;

	/// <summary>
	/// True if this has a universal selector (*)
	/// </summary>
	public bool UniversalSelector;

	/// <summary>
	/// For + combinator
	/// </summary>
	public bool AdjacentSibling;

	/// <summary>
	/// For ~ combinator
	/// </summary>
	public bool GeneralSibling;

	public StyleSelector[] AnyOf;
	public StyleSelector[] DecendantOf;
	public StyleSelector[] Has;
	public int SelfScore;

	public Func<IStyleTarget, bool> NthChild;

	public int Score
	{
		get
		{
			if ( Block != null )
			{
				// Scale specificity well above any LoadOrder so source order can never outrank it
				return Block.LoadOrder + SelfScore * 100000;
			}

			return SelfScore;
		}
	}

	bool _bloomComputed;
	ulong _selfBloomMask;
	internal ulong _requiredAncestorMask;

	// publuc ParentType [ Ascendant, Parent, Adjacent Sibling, General Sibling ]

	internal void SetClasses( string[] classes )
	{
		Classes = classes;
	}

	public void Finalize( StyleBlock block )
	{
		Block = block;

		UpdateScore();
		EnsureBloomMasks();
	}

	internal void EnsureBloomMasks()
	{
		if ( _bloomComputed )
			return;

		_bloomComputed = true;

		ulong self = 0;
		if ( Element != null )
			self |= StyleBloom.ElementBit( Element );

		if ( Id != null )
			self |= StyleBloom.IdBit( Id );

		if ( Classes != null )
		{
			for ( int i = 0; i < Classes.Length; i++ )
			{
				if ( Classes[i] != null )
					self |= StyleBloom.ClassBit( Classes[i] );
			}
		}

		ulong ancestor = 0;

		if ( Parent != null && !AdjacentSibling && !GeneralSibling )
		{
			Parent.EnsureBloomMasks();
			ancestor |= Parent._selfBloomMask | Parent._requiredAncestorMask;
		}

		if ( DecendantOf != null && DecendantOf.Length > 0 )
		{
			ulong common = ~0UL;
			for ( int i = 0; i < DecendantOf.Length; i++ )
			{
				var p = DecendantOf[i];
				p.EnsureBloomMasks();
				common &= p._selfBloomMask | p._requiredAncestorMask;
			}

			ancestor |= common;
		}

		if ( AnyOf != null && AnyOf.Length > 0 )
		{
			ulong commonSelf = ~0UL;
			ulong commonAnc = ~0UL;
			for ( int i = 0; i < AnyOf.Length; i++ )
			{
				var p = AnyOf[i];
				p.EnsureBloomMasks();
				commonSelf &= p._selfBloomMask;
				commonAnc &= p._requiredAncestorMask;
			}

			self |= commonSelf;
			ancestor |= commonAnc;
		}

		if ( Not != null )
		{
			for ( int i = 0; i < Not.Count; i++ )
				Not[i]?.EnsureBloomMasks();
		}

		_selfBloomMask = self;
		_requiredAncestorMask = ancestor;
	}

	int UpdateScore()
	{
		SelfScore = 0;

		//
		// https://developer.mozilla.org/en-US/docs/Learn/CSS/Building_blocks/Cascade_and_inheritance
		//

		// Id is the holy grail
		// "The selector with the greater value in the ID column wins no matter what the values are in the other columns"
		if ( Id != null ) SelfScore += 1000;

		// Elements score the lowest
		if ( Element != null ) SelfScore += 1;

		// Each class is counted as 10
		if ( Classes != null ) SelfScore += Classes.Count() * 10;

		// If we have any flags, count each one as 10
		if ( Flags != 0 ) SelfScore += ((int)Flags).BitsSet() * 10;

		// Nth child counts as a flag
		if ( NthChild != null ) SelfScore += 10;

		// :not doesn't count as anything special, but we do count its content score
		if ( Not != null )
		{
			foreach ( var not in Not )
				SelfScore += not.UpdateScore();
		}

		// This isn't actually perfectly accurate and you might be able to engineer weird situations
		// but it should be fine 99% of the time. If it isn't then the move is to get rid of AnyOf and 
		// whatever and collapse the & stuff into individual rules
		if ( AnyOf != null && AnyOf.Length > 0 ) SelfScore += AnyOf.Max( x => x.UpdateScore() );
		if ( DecendantOf != null && DecendantOf.Length > 0 ) SelfScore += DecendantOf.Max( x => x.UpdateScore() );

		// Add our parents score
		if ( Parent != null ) SelfScore += Parent.UpdateScore();

		//
		// You'd think things like .a > .b would score higher than .a .b, but that isn't true
		//

		return SelfScore;
	}

	public bool TestBroadphase( IStyleTarget target )
	{
		//
		// If we have element names
		//
		if ( Element != null )
		{
			if ( target.ElementName != Element )
				return false;
		}

		//
		// Id check
		//
		if ( Id != null )
		{
			if ( target.Id == null )
				return false;

			if ( !string.Equals( target.Id, Id, StringComparison.OrdinalIgnoreCase ) )
				return false;
		}

		//
		// If we have a class, you better have one too
		//
		if ( Classes != null )
		{
			if ( !target.HasClasses( Classes ) )
				return false;
		}

		return true;
	}

	/// <summary>
	/// Test whether target passes our selector test. We use forceFlag to do alternate tests for flags like ::before and ::after.
	/// It's basically added to the target's pseudo class list for the test.
	/// </summary>
	public bool Test( IStyleTarget target, PseudoClass forceFlag = PseudoClass.None )
	{
		return Test( target, forceFlag, 0 );
	}

	internal bool Test( IStyleTarget target, PseudoClass forceFlag, ulong bloomGen )
	{
		var pseudo = (target.PseudoClass & ~DerivedFlags) | forceFlag;

		if ( (Flags & PseudoClass.Root) != 0 && target.Parent == null )
			pseudo |= PseudoClass.Root;

		// The existing focus state already propagates to ancestors.
		if ( (Flags & PseudoClass.FocusWithin) != 0 && (pseudo & PseudoClass.Focus) != 0 )
			pseudo |= PseudoClass.FocusWithin;

		// Controls publish these states as classes. Read them when matching so class changes
		// use the existing selector invalidation path without a second copy of the state.
		if ( (Flags & (PseudoClass.Disabled | PseudoClass.Enabled)) != 0 )
			pseudo |= target.HasClass( "disabled" ) ? PseudoClass.Disabled : PseudoClass.Enabled;

		if ( (Flags & PseudoClass.Checked) != 0 && target.HasClass( "checked" ) )
			pseudo |= PseudoClass.Checked;

		// Not optional - need to match!
		if ( pseudo.Contains( PseudoClass.Before ) && !Flags.Contains( PseudoClass.Before ) ) return false;
		if ( pseudo.Contains( PseudoClass.After ) && !Flags.Contains( PseudoClass.After ) ) return false;

		//
		// If we have flags, you better match them 
		//
		if ( Flags != PseudoClass.None && (pseudo & Flags) != Flags )
			return false;

		//
		// :nth-child( 2 )
		//
		if ( NthChild != null && !NthChild( target ) )
		{
			return false;
		}

		if ( !TestBroadphase( target ) )
			return false;

		if ( _requiredAncestorMask != 0 && bloomGen != 0 && target is Panel panel && panel._bloomGen == bloomGen )
		{
			if ( (panel._ancestorBloomMask & _requiredAncestorMask) != _requiredAncestorMask )
				return false;
		}

		if ( Parent != null )
		{
			if ( AdjacentSibling )
			{
				// A + B: B's immediately-preceding sibling must match A
				var prev = GetPreviousSibling( target );
				if ( prev == null || !Parent.Test( prev, PseudoClass.None, bloomGen ) )
					return false;
			}
			else if ( GeneralSibling )
			{
				// A ~ B: some preceding sibling of B must match A
				var prev = GetPreviousSibling( target );
				bool matched = false;

				while ( prev != null )
				{
					if ( Parent.Test( prev, PseudoClass.None, bloomGen ) )
					{
						matched = true;
						break;
					}

					prev = GetPreviousSibling( prev );
				}

				if ( !matched )
					return false;
			}
			else if ( !Parent.TestParent( target.Parent, !ImmediateParent, bloomGen ) )
			{
				return false;
			}
		}

		if ( Has != null && Has.Length > 0 )
		{
			if ( !TestHas( target ) )
				return false;
		}

		if ( DecendantOf != null )
		{
			bool passed = false;
			foreach ( var p in DecendantOf )
			{
				if ( !p.TestParent( target.Parent, !ImmediateParent, bloomGen ) )
					continue;

				passed = true;
				break;
			}

			if ( !passed ) return false;
		}

		if ( AnyOf != null )
		{
			bool passed = false;
			foreach ( var p in AnyOf )
			{
				if ( !p.Test( target, PseudoClass.None, bloomGen ) )
					continue;

				passed = true;
				break;
			}

			if ( !passed ) return false;
		}

		if ( Not != null )
		{
			foreach ( var not in Not )
			{
				if ( not.Test( target, PseudoClass.None, bloomGen ) )
					return false;
			}
		}

		// UniversalSelector

		return true;
	}


	public bool TestParent( IStyleTarget target, bool recusive = true )
	{
		return TestParent( target, recusive, 0 );
	}

	internal bool TestParent( IStyleTarget target, bool recusive, ulong bloomGen )
	{
		if ( target == null )
			return false;

		if ( Test( target, PseudoClass.None, bloomGen ) )
			return true;

		if ( !recusive )
			return false;

		return TestParent( target.Parent, true, bloomGen );
	}

	private bool TestHas( IStyleTarget target )
	{
		foreach ( var hasSelector in Has )
		{
			if ( hasSelector.AdjacentSibling )
			{
				var nextSibling = GetNextSibling( target );

				if ( nextSibling != null && hasSelector.Test( nextSibling ) )
					return true;
			}
			else if ( hasSelector.GeneralSibling )
			{
				var sibling = GetNextSibling( target );

				while ( sibling != null )
				{
					if ( hasSelector.Test( sibling ) )
						return true;

					sibling = GetNextSibling( sibling );
				}
			}
			else if ( hasSelector.ImmediateParent )
			{
				foreach ( var child in target.Children ?? Enumerable.Empty<IStyleTarget>() )
				{
					if ( hasSelector.Test( child ) )
						return true;
				}
			}
			else
			{
				if ( TestDescendants( target, hasSelector ) )
					return true;
			}
		}

		return false;
	}

	private bool TestDescendants( IStyleTarget target, StyleSelector selector )
	{
		var children = target.Children;
		if ( children == null ) return false;

		foreach ( var child in children )
		{
			if ( selector.Test( child ) )
				return true;

			if ( TestDescendants( child, selector ) )
				return true;
		}

		return false;
	}

	private IStyleTarget GetNextSibling( IStyleTarget target )
	{
		var siblings = target.Parent?.Children;
		if ( siblings == null )
			return null;

		for ( int i = 0; i < siblings.Count; i++ )
		{
			if ( siblings[i] == target )
				return i + 1 < siblings.Count ? siblings[i + 1] : null;
		}

		return null;
	}

	private IStyleTarget GetPreviousSibling( IStyleTarget target )
	{
		var siblings = target.Parent?.Children;
		if ( siblings == null )
			return null;

		for ( int i = 0; i < siblings.Count; i++ )
		{
			if ( siblings[i] == target )
				return i > 0 ? siblings[i - 1] : null;
		}

		return null;
	}
}
