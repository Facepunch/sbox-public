using System;
using Sandbox.Physics;

namespace PhysicsTests;

/// <summary>
/// Verifies collision rules for individual tags and combinations of tags.
/// </summary>
[TestClass]
public class RulesTest
{
	private static CollisionRules Create()
	{
		var rules = new CollisionRules();

		rules.Deserialize( """
		{
		  "Defaults": {
		    "solid": "Collide",
		    "trigger": "Trigger",
		    "ladder": "Ignore",
		    "water": "Trigger",
		    "ragdoll": "Ignore",
		    "player": "Unset",
		    "enemy": "Unset"
		  },
		  "Pairs": [
		    {
		      "a": "solid",
		      "b": "solid",
		      "r": "Collide"
		    },
		    {
		      "a": "trigger",
		      "b": "solid",
		      "r": "Trigger"
		    },
		    {
		      "a": "solid",
		      "b": "trigger",
		      "r": "Collide"
		    },
		    {
		      "a": "ragdoll",
		      "b": "ragdoll",
		      "r": "Collide"
		    },
		    {
		      "a": "solid",
		      "b": "ragdoll",
		      "r": "Collide"
		    },
		    {
		      "a": "ragdoll",
		      "b": "player",
		      "r": "Ignore"
		    },
		    {
		      "a": "ragdoll",
		      "b": "enemy",
		      "r": "Ignore"
		    },
		    {
		      "a": "player",
		      "b": "player",
		      "r": "Collide"
		    },
		    {
		      "a": "player",
		      "b": "enemy",
		      "r": "Ignore"
		    },
		    {
		      "a": "enemy",
		      "b": "enemy",
		      "r": "Ignore"
		    }
		  ],
		  "__guid": "ae9f48a4-c90f-42d4-9823-fa083ec6bfec",
		  "__schema": "configdata",
		  "__type": "CollisionRules",
		  "__version": 1
		}
		""" );

		return rules;
	}

	/// <summary>
	/// Resolving a pair of collision tags must return the configured pair rule,
	/// falling back to the tag defaults when no explicit pair entry exists.
	/// </summary>
	[TestMethod]
	[DataRow( "solid", "solid", CollisionRules.Result.Collide )]
	[DataRow( "player", "enemy", CollisionRules.Result.Ignore )]
	[DataRow( "enemy", "player", CollisionRules.Result.Ignore )]
	[DataRow( "player", "player", CollisionRules.Result.Collide )]
	[DataRow( "player", "water", CollisionRules.Result.Trigger )]
	[DataRow( "water", "player", CollisionRules.Result.Trigger )]
	[DataRow( "solid", "trigger", CollisionRules.Result.Trigger )]
	[DataRow( "trigger", "solid", CollisionRules.Result.Trigger )]
	[DataRow( "unknown", "unknown", CollisionRules.Result.Collide )]
	[DataRow( "unknown", "trigger", CollisionRules.Result.Trigger )]
	public void GetPair( string left, string right, CollisionRules.Result result )
	{
		var rules = Create();

		Assert.AreEqual( result, rules.GetCollisionRule( left, right ) );
	}

	/// <summary>
	/// A single tag selects exactly the runtime tags with the requested collision result.
	/// </summary>
	[TestMethod]
	[DataRow( "player", CollisionRules.Result.Collide, "solid", "player" )]
	[DataRow( "solid", CollisionRules.Result.Collide, "solid", "ragdoll", "player", "enemy" )]
	[DataRow( "player", CollisionRules.Result.Trigger, "trigger", "water" )]
	public void FromTag( string tag, CollisionRules.Result result, params string[] expected )
	{
		var rules = Create();
		StringToken tagToken = tag;
		var set = rules.RuntimeTags
			.Where( x => rules.GetCollisionRule( x, tagToken ) == result )
			.ToHashSet();

		// Tokens are case-insensitive; the reverse cache may retain another spelling.
		CollectionAssert.AreEquivalent( expected.Select( value => (StringToken)value ).ToArray(), set.ToArray() );
	}

	/// <summary>
	/// Issue #1582: the collision matrix editor must show tags that only appear in pair rules
	/// (no default), and deleting such a tag must remove its pairs from the saved config.
	/// </summary>
	[TestMethod]
	public void CollisionMatrixShowsAndDeletesPairOnlyTags()
	{
		var rules = new CollisionRules();

		rules.Deserialize( """
		{
		  "Defaults": {
		    "solid": "Collide",
		    "trigger": "Trigger",
		    "ladder": "Ignore"
		  },
		  "Pairs": [
		    { "a": "solid", "b": "solid", "r": "Collide" },
		    { "a": "trigger", "b": "playerclip", "r": "Ignore" },
		    { "a": "trigger", "b": "solid", "r": "Trigger" },
		    { "a": "playerclip", "b": "solid", "r": "Collide" }
		  ],
		  "__guid": "00000000-0000-0000-0000-000000000000",
		  "__schema": "configdata",
		  "__type": "CollisionRules",
		  "__version": 1
		}
		""" );

		var tags = Editor.EditorUtility.GetCollisionMatrixTags( rules );
		var shown = string.Join( ", ", tags );

		Assert.AreEqual( 1, tags.Count( x => x == "playerclip" ), shown );
		CollectionAssert.AreEquivalent( new[] { "solid", "trigger", "ladder", "playerclip" }, tags, shown );

		Editor.EditorUtility.RemoveCollisionTag( rules, "playerclip" );

		var reloaded = new CollisionRules();
		reloaded.Deserialize( rules.Serialize().ToJsonString() );

		Assert.IsFalse( reloaded.Pairs.ContainsKey( ("trigger", "playerclip") ) );
		Assert.IsFalse( reloaded.Pairs.ContainsKey( ("playerclip", "solid") ) );
		Assert.AreEqual( CollisionRules.Result.Collide, reloaded.Pairs[("solid", "solid")] );
		Assert.AreEqual( CollisionRules.Result.Trigger, reloaded.Pairs[("trigger", "solid")] );
		Assert.AreEqual( CollisionRules.Result.Ignore, reloaded.Defaults["ladder"] );
		CollectionAssert.AreEquivalent( new[] { "solid", "trigger", "ladder" }, Editor.EditorUtility.GetCollisionMatrixTags( reloaded ) );
	}

	/// <summary>
	/// Issue #1582: both ends of a pair are shown when neither has a default, and deleting a tag
	/// removes every rule that uses it from the saved config, however each rule spells it.
	/// </summary>
	[TestMethod]
	public void CollisionMatrixDeletesMixedCaseTags()
	{
		var rules = new CollisionRules();

		rules.Deserialize( """
		{
		  "Defaults": {
		    "solid": "Collide",
		    "trigger": "Trigger",
		    "Ladder": "Ignore"
		  },
		  "Pairs": [
		    { "a": "solid", "b": "solid", "r": "Collide" },
		    { "a": "PlayerClip", "b": "solid", "r": "Collide" },
		    { "a": "trigger", "b": "playerclip", "r": "Ignore" },
		    { "a": "PLAYERCLIP", "b": "vehicle", "r": "Ignore" },
		    { "a": "ladder", "b": "solid", "r": "Trigger" },
		    { "a": "vehicle", "b": "debris", "r": "Ignore" }
		  ],
		  "__guid": "00000000-0000-0000-0000-000000000000",
		  "__schema": "configdata",
		  "__type": "CollisionRules",
		  "__version": 1
		}
		""" );

		var tags = Editor.EditorUtility.GetCollisionMatrixTags( rules );
		var shown = string.Join( ", ", tags );

		// "debris" and "vehicle" only ever appear together or alongside another tag without a default
		CollectionAssert.AreEquivalent(
			new[] { "solid", "trigger", "ladder", "playerclip", "vehicle", "debris" },
			tags.Select( x => x.ToLowerInvariant() ).ToArray(), shown );

		// The default's own spelling is the one listed, otherwise its value can't be looked up
		CollectionAssert.Contains( tags, "Ladder", shown );

		// Delete using the spelling the matrix shows, like the context menu does
		Editor.EditorUtility.RemoveCollisionTag( rules, tags.Single( x => x.Equals( "playerclip", StringComparison.OrdinalIgnoreCase ) ) );
		Editor.EditorUtility.RemoveCollisionTag( rules, "Ladder" );

		var saved = rules.Serialize().ToJsonString();

		Assert.IsFalse( saved.Contains( "playerclip", StringComparison.OrdinalIgnoreCase ), saved );
		Assert.IsFalse( saved.Contains( "ladder", StringComparison.OrdinalIgnoreCase ), saved );

		var reloaded = new CollisionRules();
		reloaded.Deserialize( saved );

		Assert.AreEqual( 2, reloaded.Pairs.Count, saved );
		Assert.AreEqual( CollisionRules.Result.Collide, reloaded.Pairs[("solid", "solid")] );
		Assert.AreEqual( CollisionRules.Result.Ignore, reloaded.Pairs[("vehicle", "debris")] );
		CollectionAssert.AreEquivalent( new[] { "solid", "trigger", "vehicle", "debris" }, Editor.EditorUtility.GetCollisionMatrixTags( reloaded ) );
	}

	/// <summary>
	/// Issue #1582: a pair-only tag is listed under one spelling, but its rules may be saved with another
	/// spelling and in the opposite order. The matrix must read and update those rules, not add new ones.
	/// </summary>
	[TestMethod]
	public void CollisionMatrixEditsMixedCasePair()
	{
		var rules = new CollisionRules();

		rules.Deserialize( """
		{
		  "Defaults": {
		    "solid": "Collide",
		    "trigger": "Trigger"
		  },
		  "Pairs": [
		    { "a": "PlayerClip", "b": "trigger", "r": "Trigger" },
		    { "a": "playerclip", "b": "solid", "r": "Ignore" }
		  ],
		  "__guid": "00000000-0000-0000-0000-000000000000",
		  "__schema": "configdata",
		  "__type": "CollisionRules",
		  "__version": 2
		}
		""" );

		// Each cell's left tag is the one listed first, so this pair is looked up as solid, PlayerClip
		// while the config has playerclip, solid
		var tags = Editor.EditorUtility.GetCollisionMatrixTags( rules );
		CollectionAssert.AreEqual( new[] { "solid", "trigger", "PlayerClip" }, tags, string.Join( ", ", tags ) );
		var (left, right) = (tags[0], tags[2]);

		Assert.AreEqual( CollisionRules.Result.Ignore, Editor.EditorUtility.GetCollisionPair( rules, left, right ) );

		// Loading keeps the least colliding duplicate, so a leftover Ignore rule would win over this
		Editor.EditorUtility.SetCollisionPair( rules, left, right, CollisionRules.Result.Collide );

		var saved = rules.Serialize();
		var json = saved.ToJsonString();
		Assert.AreEqual( 2, saved["Pairs"].AsArray().Count, json );

		var reloaded = new CollisionRules();
		reloaded.Deserialize( json );

		Assert.AreEqual( 2, reloaded.Pairs.Count, json );
		Assert.AreEqual( CollisionRules.Result.Collide, Editor.EditorUtility.GetCollisionPair( reloaded, left, right ), json );
		Assert.AreEqual( CollisionRules.Result.Collide, reloaded.GetCollisionRule( "playerclip", "solid" ), json );
		Assert.AreEqual( CollisionRules.Result.Trigger, Editor.EditorUtility.GetCollisionPair( reloaded, tags[1], right ), json );
	}

	/// <summary>
	/// Defaults are keyed by exact spelling, so one that differs from a built-in tag only by case
	/// must stay listed or its rule would apply without being visible.
	/// </summary>
	[TestMethod]
	public void CollisionMatrixShowsEveryDefault()
	{
		var rules = new CollisionRules();
		rules.Defaults.Clear();
		rules.Defaults["Solid"] = CollisionRules.Result.Ignore;

		CollectionAssert.Contains( Editor.EditorUtility.GetCollisionMatrixTags( rules ), "Solid" );
	}

	/// <summary>
	/// Defaults that differ only by case are separate rows, so deleting one must keep the other
	/// in the saved config. Pairs ignore case, so they go with either spelling.
	/// </summary>
	[TestMethod]
	public void CollisionMatrixDeleteKeepsOtherSpellingDefault()
	{
		foreach ( var (deleted, kept, keptResult) in new[]
		{
			("Solid", "solid", CollisionRules.Result.Collide),
			("solid", "Solid", CollisionRules.Result.Ignore)
		} )
		{
			var rules = new CollisionRules();

			rules.Deserialize( """
			{
			  "Defaults": {
			    "solid": "Collide",
			    "Solid": "Ignore",
			    "trigger": "Trigger"
			  },
			  "Pairs": [
			    { "a": "solid", "b": "trigger", "r": "Trigger" },
			    { "a": "Solid", "b": "playerclip", "r": "Collide" },
			    { "a": "trigger", "b": "playerclip", "r": "Ignore" }
			  ],
			  "__guid": "00000000-0000-0000-0000-000000000000",
			  "__schema": "configdata",
			  "__type": "CollisionRules",
			  "__version": 2
			}
			""" );

			// Both spellings are loaded and can be picked in the matrix
			var tags = Editor.EditorUtility.GetCollisionMatrixTags( rules );
			CollectionAssert.AreEquivalent( new[] { "solid", "Solid", "trigger", "playerclip" }, tags, string.Join( ", ", tags ) );

			Editor.EditorUtility.RemoveCollisionTag( rules, deleted );

			var saved = rules.Serialize().ToJsonString();
			var reloaded = new CollisionRules();
			reloaded.Deserialize( saved );

			CollectionAssert.AreEquivalent( new[] { kept, "trigger" }, reloaded.Defaults.Keys.ToArray(), saved );
			Assert.AreEqual( keptResult, reloaded.Defaults[kept], saved );

			Assert.AreEqual( 1, reloaded.Pairs.Count, saved );
			Assert.AreEqual( CollisionRules.Result.Ignore, reloaded.Pairs[("trigger", "playerclip")], saved );
		}
	}

	/// <summary>
	/// Combined tags select runtime tags using the strongest applicable collision rule.
	/// </summary>
	[TestMethod]
	[DataRow( "enemy,player", CollisionRules.Result.Collide, "solid" )]
	[DataRow( "player,trigger", CollisionRules.Result.Collide )]
	[DataRow( "player,trigger", CollisionRules.Result.Trigger, "solid", "trigger", "water", "player" )]
	public void FromTags( string tagsCsv, CollisionRules.Result result, params string[] expected )
	{
		var tags = tagsCsv.Split( ',' );

		var rules = Create();
		var set = rules.RuntimeTags
			.Where( x =>
			{
				var r = CollisionRules.Result.Collide;
				foreach ( var tag in tags )
				{
					var cr = rules.GetCollisionRule( x, tag );
					if ( cr > r ) r = cr;
				}
				return r == result;
			} )
			.ToHashSet();

		// Tokens are case-insensitive; the reverse cache may retain another spelling.
		CollectionAssert.AreEquivalent( expected.Select( value => (StringToken)value ).ToArray(), set.ToArray() );
	}
}
