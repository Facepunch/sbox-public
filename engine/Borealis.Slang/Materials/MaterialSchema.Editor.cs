namespace Borealis.Slang;

/// <summary>
/// How a material editor lays a schema out, as the native material editor did: each property's name for the UI, the order
/// properties are listed in (by <see cref="UiGroup"/>), and the feature values the rules rule out.
/// </summary>
public sealed partial class MaterialSchema
{
	/// <summary>A property as an editor lists it: under a heading and subgroup (either can be empty), with its name for the UI.</summary>
	public readonly record struct ListedProperty( Property Property, string Heading, string Subgroup, string DisplayName );

	/// <summary>A visible feature as an editor lists it: under its parsed heading (defaulting to <c>"Features"</c> when omitted) and optional subgroup.</summary>
	public readonly record struct ListedFeature( Feature Feature, string Heading, string Subgroup );

	/// <summary>Default heading for features whose group omits one.</summary>
	const string DefaultFeatureHeading = "Features";

	/// <summary>Where an order isn't given: listed after every one that is.</summary>
	const int Unordered = -1;

	static readonly string[] VariablePrefixes = ["g_vec", "g_fl", "g_v", "g_m", "g_n", "g_b", "m_vec", "m_fl", "m_v", "m_m", "m_n", "m_b"];

	/// <summary>
	/// A property's name for the UI: its type prefix (<c>g_fl</c>) and a texture's <c>Texture</c> dropped, words split at
	/// capitals and numbers (<c>g_flMetalness2</c> is <c>Metalness 2</c>, <c>TextureColor</c> is <c>Color</c>).
	/// </summary>
	public static string DisplayName( string name )
	{
		name ??= "";
		foreach ( var prefix in VariablePrefixes )
		{
			if ( name.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) { name = name[prefix.Length..]; break; }
		}

		if ( name.StartsWith( "g_", StringComparison.Ordinal ) ) name = name[2..];

		var text = new System.Text.StringBuilder( name.Length + 8 );
		for ( int i = 0; i < name.Length; i++ )
		{
			if ( i > 0 && char.IsAsciiDigit( name[i] ) )
			{
				// A number is a word of its own
				text.Append( ' ' );
				while ( i < name.Length && char.IsAsciiDigit( name[i] ) ) text.Append( name[i++] );
				if ( i >= name.Length ) break;
			}

			if ( i > 0 && char.IsAsciiLetterUpper( name[i] ) ) text.Append( ' ' );
			text.Append( name[i] );
		}

		var result = text.ToString();
		return result.StartsWith( "Texture ", StringComparison.Ordinal ) ? result["Texture ".Length..] : result;
	}

	/// <summary>
	/// The properties in the order an editor lists them, as the native material editor sorted them: headings by order (the
	/// first property of a heading giving one sets it for all, falling back to a feature's heading order when properties
	/// omit one), unordered and then by name; within one, subgroups and properties outside any (sorted among the subgroups
	/// by their own order and name), each subgroup's by order, then name. Properties with no heading come last.
	/// </summary>
	public IReadOnlyList<ListedProperty> EditorOrder()
	{
		var headingOrders = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var subgroupOrders = new Dictionary<(string, string), int>( HeadingSubgroupComparer.Instance );
		foreach ( var property in Properties )
		{
			var group = property.Group;
			if ( group.HeadingOrder is { } heading ) headingOrders.TryAdd( group.Heading, Math.Max( 0, heading ) );
			if ( group.SubgroupOrder is { } subgroup ) subgroupOrders.TryAdd( (group.Heading, group.Subgroup), Math.Max( 0, subgroup ) );
		}

		foreach ( var feature in Features )
		{
			if ( feature.Hidden || feature.Max <= feature.Min ) continue;
			var group = UiGroup.Parse( feature.Group );
			if ( group.HeadingOrder is { } heading )
				headingOrders.TryAdd( group.Heading.Length > 0 ? group.Heading : DefaultFeatureHeading, Math.Max( 0, heading ) );
		}

		var listed = Properties.Select( p => new Entry(
			new ListedProperty( p, p.Group.Heading, p.Group.Subgroup, DisplayName( p.Name ) ),
			headingOrders.GetValueOrDefault( p.Group.Heading, Unordered ),
			subgroupOrders.GetValueOrDefault( (p.Group.Heading, p.Group.Subgroup), Unordered ),
			p.Group.Order is { } order ? Math.Max( 0, order ) : Unordered ) ).ToList();

		listed.Sort( Compare );
		return listed.Select( e => e.Listed ).ToList();
	}

	/// <summary>
	/// The visible features in the order an editor lists them: each feature's <see cref="Feature.Group"/> parsed as a
	/// <see cref="UiGroup"/> (falling back to <c>"Features"</c> when the heading is empty), groups with an explicit heading
	/// order sorted ascending (then by heading name), unordered groups kept in their declaration order, and features within
	/// each group sorted by item order then declaration order.
	/// </summary>
	public IReadOnlyList<ListedFeature> EditorFeatureOrder()
	{
		var headingOrders = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var headingFirstIndex = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var parsed = new List<(Feature Feature, UiGroup Group, string Heading, int Index)>();

		for ( int i = 0; i < Features.Count; i++ )
		{
			var feature = Features[i];
			if ( feature.Hidden || feature.Max <= feature.Min ) continue;

			var group = UiGroup.Parse( feature.Group );
			var heading = group.Heading.Length > 0 ? group.Heading : DefaultFeatureHeading;
			headingFirstIndex.TryAdd( heading, i );
			if ( group.HeadingOrder is { } headingOrder ) headingOrders.TryAdd( heading, Math.Max( 0, headingOrder ) );
			parsed.Add( (feature, group, heading, i) );
		}

		var entries = parsed.Select( x => new FeatureEntry(
			new ListedFeature( x.Feature, x.Heading, x.Group.Subgroup ),
			headingOrders.GetValueOrDefault( x.Heading, Unordered ),
			headingFirstIndex[x.Heading],
			x.Group.Order is { } order ? Math.Max( 0, order ) : Unordered,
			x.Index ) ).ToList();

		entries.Sort( CompareFeature );
		return entries.Select( e => e.Listed ).ToList();
	}

	readonly record struct Entry( ListedProperty Listed, int HeadingOrder, int SubgroupOrder, int Order );

	readonly record struct FeatureEntry( ListedFeature Listed, int HeadingOrder, int HeadingFirstIndex, int Order, int DeclarationIndex );

	static int CompareFeature( FeatureEntry l, FeatureEntry r )
	{
		if ( OrderCompare( l.HeadingOrder, r.HeadingOrder ) is var headingOrder and not 0 ) return headingOrder;

		if ( !string.Equals( l.Listed.Heading, r.Listed.Heading, StringComparison.OrdinalIgnoreCase ) )
		{
			return l.HeadingOrder != Unordered
				? string.Compare( l.Listed.Heading, r.Listed.Heading, StringComparison.OrdinalIgnoreCase )
				: l.HeadingFirstIndex.CompareTo( r.HeadingFirstIndex );
		}

		if ( OrderCompare( l.Order, r.Order ) is var order and not 0 ) return order;
		return l.DeclarationIndex.CompareTo( r.DeclarationIndex );
	}

	static int Compare( Entry l, Entry r )
	{
		// No heading: at the bottom
		var lHeading = l.Listed.Heading;
		var rHeading = r.Listed.Heading;
		if ( lHeading.Length == 0 != (rHeading.Length == 0) ) return lHeading.Length == 0 ? 1 : -1;

		if ( OrderCompare( l.HeadingOrder, r.HeadingOrder ) is var heading and not 0 ) return heading;
		if ( string.Compare( lHeading, rHeading, StringComparison.OrdinalIgnoreCase ) is var name and not 0 ) return name;

		// One outside a subgroup sorts among the subgroups by its own order and name
		var lSub = l.Listed.Subgroup;
		var rSub = r.Listed.Subgroup;
		var lSubOrder = l.SubgroupOrder == Unordered && lSub.Length == 0 ? l.Order : l.SubgroupOrder;
		var rSubOrder = r.SubgroupOrder == Unordered && rSub.Length == 0 ? r.Order : r.SubgroupOrder;
		if ( OrderCompare( lSubOrder, rSubOrder ) is var sub and not 0 ) return sub;

		var lSubName = lSub.Length == 0 ? l.Listed.DisplayName : lSub.TrimStart( '!' );
		var rSubName = rSub.Length == 0 ? r.Listed.DisplayName : rSub.TrimStart( '!' );
		if ( string.Compare( lSubName, rSubName, StringComparison.OrdinalIgnoreCase ) is var subName and not 0 ) return subName;

		if ( OrderCompare( l.Order, r.Order ) is var order and not 0 ) return order;
		return string.Compare( l.Listed.DisplayName, r.Listed.DisplayName, StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>Given orders first, lowest first; then the ones without.</summary>
	static int OrderCompare( int l, int r )
	{
		if ( l == r ) return 0;
		if ( l == Unordered ) return 1;
		if ( r == Unordered ) return -1;
		return l.CompareTo( r );
	}

	sealed class HeadingSubgroupComparer : IEqualityComparer<(string, string)>
	{
		public static readonly HeadingSubgroupComparer Instance = new();
		public bool Equals( (string, string) x, (string, string) y ) => StringComparer.OrdinalIgnoreCase.Equals( x.Item1, y.Item1 ) && StringComparer.OrdinalIgnoreCase.Equals( x.Item2, y.Item2 );
		public int GetHashCode( (string, string) obj ) => HashCode.Combine( StringComparer.OrdinalIgnoreCase.GetHashCode( obj.Item1 ), StringComparer.OrdinalIgnoreCase.GetHashCode( obj.Item2 ) );
	}

	/// <summary>
	/// For each feature, by name, the rule (an index into <see cref="Rules"/>) ruling out each of its values with the
	/// features as they are, or -1 where none does, as the native material editor worked it out. A feature not in
	/// <paramref name="values"/> is at its lowest value. A two-value feature can be turned on when its value 1 isn't ruled out.
	/// </summary>
	public IReadOnlyDictionary<string, int[]> RuledOut( IReadOnlyDictionary<string, int> values )
	{
		var result = new Dictionary<string, int[]>( StringComparer.OrdinalIgnoreCase );
		foreach ( var feature in Features ) result[feature.Name] = Enumerable.Repeat( -1, Math.Max( 0, feature.Max + 1 ) ).ToArray();

		int Value( string feature ) => values.TryGetValue( feature, out var value ) ? value
			: values.FirstOrDefault( v => string.Equals( v.Key, feature, StringComparison.OrdinalIgnoreCase ) ) is { Key: not null } found ? found.Value
			: FindFeature( feature )?.Min ?? 0;

		bool Matches( Rule rule, int i )
		{
			var (feature, wanted) = rule.Features[i];
			var value = Value( feature );
			return wanted == -1 ? value != 0 : value == wanted;
		}

		void RuleOut( Rule rule, int i, int index )
		{
			var (feature, wanted) = rule.Features[i];
			if ( !result.TryGetValue( feature, out var ruled ) ) return;
			if ( wanted == -1 )
			{
				for ( int k = 0; k < ruled.Length; k++ )
					if ( ruled[k] == -1 ) ruled[k] = index;
			}
			else if ( wanted >= 0 && wanted < ruled.Length && ruled[wanted] == -1 )
			{
				ruled[wanted] = index;
			}
		}

		for ( int index = 0; index < Rules.Count; index++ )
		{
			var rule = Rules[index];
			if ( rule.Kind == RuleKind.Requires )
			{
				// Only the parents decide whether the child can be on
				var found = 0;
				for ( int i = 1; i < rule.Features.Count; i++ )
					if ( Matches( rule, i ) ) found++;
				if ( found < rule.Count ) RuleOut( rule, 0, index );
				continue;
			}

			var on = 0;
			var lastOn = 0;
			for ( int i = 0; i < rule.Features.Count; i++ )
			{
				var match = Matches( rule, i );
				if ( on < rule.Count )
				{
					if ( match ) { on++; lastOn = i; }
				}
				else
				{
					RuleOut( rule, i, index );
				}
			}

			// With the most allowed on, the ones before the last that are off can't be turned on either
			if ( on >= rule.Count )
			{
				for ( int i = 0; i < lastOn; i++ )
				{
					var (feature, wanted) = rule.Features[i];
					var value = Value( feature );
					if ( wanted == -1 ? value == 0 : value != wanted ) RuleOut( rule, i, index );
				}
			}
		}

		return result;
	}
}
