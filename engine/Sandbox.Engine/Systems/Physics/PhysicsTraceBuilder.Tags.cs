namespace Sandbox
{
	public partial struct PhysicsTraceBuilder
	{
		[Flags]
		enum TagListOverflow
		{
			None = 0,
			Any = 1 << 0,
			Require = 1 << 1,
			Exclude = 1 << 2,
		}

		static int _warnedTagListOverflow;

		static void WarnTagListOverflow( TagListOverflow list, StringToken tag )
		{
			var bit = (int)list;
			if ( (System.Threading.Interlocked.Or( ref _warnedTagListOverflow, bit ) & bit) != 0 )
				return;

			var listName = list switch
			{
				TagListOverflow.Any => nameof( PhysicsTrace.Request.TagAny ),
				TagListOverflow.Require => nameof( PhysicsTrace.Request.TagRequire ),
				_ => nameof( PhysicsTrace.Request.TagExclude ),
			};

			var tagName = StringToken.GetValue( tag.Value );
			var dropped = string.IsNullOrEmpty( tagName ) ? $"token {tag.Value}" : $"'{tagName}'";
			Log.Warning( $"PhysicsTraceBuilder: {listName} exceeded {PhysicsTrace.Request.NumTagFields} entries, ignoring {dropped} and any further overflow" );
		}

		internal static void ResetOverflowWarnings() => System.Threading.Interlocked.Exchange( ref _warnedTagListOverflow, 0 );

		internal unsafe PhysicsTraceBuilder WithOptionalTag( StringToken tag )
		{
			if ( tag.Value == 0 ) return this;

			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
			{
				if ( request.TagAny[i] == tag.Value ) return this;

				if ( request.TagAny[i] == 0 )
				{
					request.TagAny[i] = tag.Value;
					return this;
				}
			}

			WarnTagListOverflow( TagListOverflow.Any, tag );
			return this;
		}

		/// <summary>
		/// Only return entities with this tag. Subsequent calls to this will add multiple requirements
		/// and they'll all have to be met (ie, the entity will need all tags).
		/// </summary>
		public unsafe PhysicsTraceBuilder WithTag( StringToken ident )
		{
			if ( ident.Value == 0 ) return this;

			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
			{
				if ( request.TagRequire[i] == ident.Value ) return this;

				if ( request.TagRequire[i] == 0 )
				{
					request.TagRequire[i] = ident.Value;
					return this;
				}
			}

			WarnTagListOverflow( TagListOverflow.Require, ident );
			return this;
		}

		/// <summary>
		/// Only return with all of these tags
		/// </summary>
		public unsafe PhysicsTraceBuilder WithAllTags( params string[] tags )
		{
			var t = this;

			foreach ( var tag in tags )
			{
				t = t.WithTag( tag );
			}

			return t;
		}

		/// <summary>
		/// Only return with all of these tags
		/// </summary>
		public unsafe PhysicsTraceBuilder WithAllTags( ITagSet tags )
		{
			if ( tags is null ) return this;

			var t = this;

			foreach ( var tag in tags.TryGetAll() )
			{
				t = t.WithTag( tag );
			}

			return t;
		}

		/// <summary>
		/// Only return entities with any of these tags
		/// </summary>
		public unsafe PhysicsTraceBuilder WithAnyTags( params string[] tags )
		{
			var t = this;

			foreach ( var tag in tags )
			{
				t = t.WithOptionalTag( tag );
			}

			return t;
		}

		/// <summary>
		/// Only return entities with any of these tags (using ints)
		/// </summary>
		internal unsafe PhysicsTraceBuilder WithAnyTags( IReadOnlySet<uint> tags )
		{
			if ( tags is null ) return this;

			var t = this;

			if ( tags is HashSet<uint> tokenSet )
			{
				foreach ( var token in tokenSet ) t = t.WithOptionalTag( new StringToken( token ) );
				return t;
			}

			foreach ( var token in tags )
			{
				t = t.WithOptionalTag( new StringToken( token ) );
			}

			return t;
		}

		/// <summary>
		/// Only return with any of these tags
		/// </summary>
		public unsafe PhysicsTraceBuilder WithAnyTags( ITagSet tags )
		{
			if ( tags is null ) return this;

			var t = this;

			if ( tags is TagSet tagSet )
			{
				foreach ( var token in tagSet.TokenSet ) t = t.WithOptionalTag( new StringToken( token ) );
				return t;
			}

			foreach ( var tag in tags.TryGetAll() )
			{
				t = t.WithOptionalTag( tag );
			}

			return t;
		}

		/// <summary>
		/// Only return without this tag
		/// </summary>
		public unsafe PhysicsTraceBuilder WithoutTag( StringToken tag )
		{
			if ( tag.Value == 0 ) return this;

			for ( int i = 0; i < PhysicsTrace.Request.NumTagFields; i++ )
			{
				if ( request.TagExclude[i] == tag.Value ) return this;

				if ( request.TagExclude[i] == 0 )
				{
					request.TagExclude[i] = tag.Value;
					return this;
				}
			}

			WarnTagListOverflow( TagListOverflow.Exclude, tag );
			return this;
		}

		/// <summary>
		/// Only return without any of these tags
		/// </summary>
		public unsafe PhysicsTraceBuilder WithoutTags( params string[] tags )
		{
			var t = this;

			foreach ( var tag in tags )
			{
				t = t.WithoutTag( tag );
			}

			return t;
		}

		/// <summary>
		/// Only return without any of these tags
		/// </summary>
		public unsafe PhysicsTraceBuilder WithoutTags( ITagSet tags )
		{
			if ( tags is null ) return this;

			var t = this;

			if ( tags is TagSet tagSet )
			{
				foreach ( var token in tagSet.TokenSet ) t = t.WithoutTag( new StringToken( token ) );
				return t;
			}

			foreach ( var tag in tags.TryGetAll() )
			{
				t = t.WithoutTag( tag );
			}

			return t;
		}

		/// <summary>
		/// Hit (<paramref name="hit"/>) or skip shapes with a rule tag. Uses the tag's bit when it has one, else the tag lists.
		/// </summary>
		private PhysicsTraceBuilder WithRuleTag( CollisionTagBits tagBits, StringToken tag, bool hit )
		{
			if ( tagBits is not null && tagBits.TryGetBit( tag.Value, out var bit ) )
			{
				if ( hit ) request.RuleAnyMask |= 1ul << bit;
				else request.RuleExcludeMask |= 1ul << bit;
				return this;
			}

			return hit ? WithOptionalTag( tag ) : WithoutTag( tag );
		}

		/// <summary>
		/// The request's rule masks were built with <paramref name="sourceBits"/>. Re-express them in this world's
		/// bits, moving tags it has no bit for to the tag lists.
		/// </summary>
		internal PhysicsTraceBuilder RetargetRuleMasks( CollisionTagBits sourceBits )
		{
			var tagBits = targetWorld.RuleTagBits;
			if ( sourceBits == tagBits || (request.RuleAnyMask | request.RuleExcludeMask) == 0 )
				return this;

			var t = this;
			var anyMask = request.RuleAnyMask;
			var excludeMask = request.RuleExcludeMask;
			t.request.RuleAnyMask = 0;
			t.request.RuleExcludeMask = 0;

			if ( sourceBits is null )
				return t;

			for ( ; anyMask != 0; anyMask &= anyMask - 1 )
				t = t.WithRuleTag( tagBits, new StringToken( sourceBits.GetToken( System.Numerics.BitOperations.TrailingZeroCount( anyMask ) ) ), true );

			for ( ; excludeMask != 0; excludeMask &= excludeMask - 1 )
				t = t.WithRuleTag( tagBits, new StringToken( sourceBits.GetToken( System.Numerics.BitOperations.TrailingZeroCount( excludeMask ) ) ), false );

			return t;
		}

		/// <summary>
		/// Use the collision rules of the given tag.
		/// </summary>
		/// <param name="tag">Which tag this trace will adopt the collision rules of.</param>
		/// <param name="asTrigger">If true, trace against triggers only. Otherwise, trace for collisions (default).</param>
		public readonly PhysicsTraceBuilder WithCollisionRules( string tag, bool asTrigger = false )
		{
			var t = this;
			var maxHitResult = asTrigger ? CollisionRules.Result.Trigger : CollisionRules.Result.Collide;
			var collisionRules = targetWorld.CollisionRules;
			var tagBits = targetWorld.RuleTagBits;
			var tagDefaults = collisionRules.RuntimeTagDefaults;
			StringToken tagToken = tag;
			var tagDefault = tagDefaults.GetValueOrDefault( tagToken );

			foreach ( var (other, otherDefault) in tagDefaults )
			{
				var result = collisionRules.GetCollisionRule( other, tagToken, otherDefault, tagDefault );
				t = t.WithRuleTag( tagBits, other, result <= maxHitResult );
			}

			if ( asTrigger )
			{
				t = t.HitTriggers();
			}

			return t;
		}

		/// <summary>
		/// Use the collision rules for the given set of tags.
		/// </summary>
		/// <param name="tags">Which tags this trace will adopt the collision rules of.</param>
		/// <param name="asTrigger">If true, trace against triggers only. Otherwise, trace for collisions (default).</param>
		public readonly PhysicsTraceBuilder WithCollisionRules( IEnumerable<string> tags, bool asTrigger = false )
		{
			var t = this;
			var maxHitResult = asTrigger ? CollisionRules.Result.Trigger : CollisionRules.Result.Collide;
			var collisionRules = targetWorld.CollisionRules;

			// Snapshot tags once so we don't box the enumerator per-tag inside the RuntimeTags loop.
			// 64 is 4x SBOX_MAX_COLLISION_TAG_COUNT, so it covers anything that can affect collision.
			Span<StringToken> tagTokens = stackalloc StringToken[64];
			int tagCount = 0;
			// Game tags are already tokenized, enumerating their strings would box an enumerator
			if ( tags is GameTags gameTags && gameTags.GetTokens() is HashSet<uint> tokenSet )
			{
				foreach ( var token in tokenSet )
				{
					if ( tagCount >= tagTokens.Length )
					{
						Log.Warning( $"WithCollisionRules: tag set exceeded {tagTokens.Length} entries, ignoring the rest" );
						break;
					}
					tagTokens[tagCount++] = new StringToken( token );
				}
			}
			else
			{
				foreach ( var tag in tags )
				{
					if ( tagCount >= tagTokens.Length )
					{
						Log.Warning( $"WithCollisionRules: tag set exceeded {tagTokens.Length} entries, ignoring the rest" );
						break;
					}
					tagTokens[tagCount++] = tag;
				}
			}
			tagTokens = tagTokens[..tagCount];
			var tagBits = targetWorld.RuleTagBits;

			foreach ( var other in collisionRules.RuntimeTags )
			{
				var result = CollisionRules.Result.Collide;
				foreach ( var tag in tagTokens )
				{
					var r = collisionRules.GetCollisionRule( other, tag );
					if ( r > result ) result = r;
				}
				t = t.WithRuleTag( tagBits, other, result <= maxHitResult );
			}

			if ( asTrigger )
			{
				t = t.HitTriggers();
			}

			return t;
		}
	}
}
