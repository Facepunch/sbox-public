using Sandbox.UI;
using Sandbox.UI.Construct;
using Item = Sandbox.Storage.QueryItem;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;

namespace Editor;

public sealed partial class AssetWorkshop
{
	// Keep the acknowledged counts with their catalog snapshot when navigating Back.
	// A pending vote belongs to the item even if its details page has been closed.
	sealed class VoteState( Item item )
	{
		internal readonly Item Item = item;
		internal bool? Current;
		internal bool Busy;
		internal string Error;
	}

	readonly Dictionary<ulong, VoteState> votes = new();
	PanelButton upvote;
	PanelButton downvote;
	PanelLabel voteMessage;

	void AddVoting( Panel title, Panel heading, Item item )
	{
		var buttons = title.Add.Panel( "buttongroup" );
		upvote = buttons.AddChild( new PanelButton( null, "thumb_up", () => _ = SubmitVoteAsync( item.Id, true ) ) );
		downvote = buttons.AddChild( new PanelButton( null, "thumb_down", () => _ = SubmitVoteAsync( item.Id, false ) ) );
		voteMessage = heading.Add.Label( "", "warning" );

		if ( votes.TryGetValue( item.Id, out var state ) && (ReferenceEquals( state.Item, item ) || state.Busy) )
		{
			UpdateVoteButtons( state );
			return;
		}

		state = new( item );
		votes[item.Id] = state;
		_ = LoadVoteAsync( state );
	}

	async Task LoadVoteAsync( VoteState state )
	{
		state.Busy = true;
		UpdateVoteButtons( state );
		try
		{
			state.Current = await state.Item.GetVoteAsync();
		}
		catch ( Exception )
		{
			state.Error = "Couldn't load your Steam vote.";
		}
		finally
		{
			FinishVote( state );
		}
	}

	async Task SubmitVoteAsync( ulong id, bool up )
	{
		var state = votes[id];
		if ( state.Busy || state.Current == up ) return;

		state.Busy = true;
		state.Error = null;
		UpdateVoteButtons( state );
		try
		{
			if ( !await state.Item.VoteAsync( up ) )
			{
				state.Error = "Steam couldn't save your vote. Try again.";
				return;
			}

			state.Current = up;
			var result = await new Storage.Query { FileIds = [id] }.Run();
			var updated = result.Items.FirstOrDefault();
			if ( updated is null )
			{
				state.Error = "Steam saved your vote. The updated totals are unavailable.";
				return;
			}

			state.Item.VotesUp = updated.VotesUp;
			state.Item.VotesDown = updated.VotesDown;
		}
		catch ( Exception )
		{
			state.Error = state.Current == up ? "Steam saved your vote. The updated totals are unavailable." : "Steam couldn't save your vote. Try again.";
		}
		finally
		{
			FinishVote( state );
		}
	}

	void FinishVote( VoteState state )
	{
		state.Busy = false;
		if ( selected?.Id != state.Item.Id && !ids.Contains( state.Item.Id ) )
			votes.Remove( state.Item.Id );

		UpdateVoteButtons( state );
	}

	void UpdateVoteButtons( VoteState state )
	{
		if ( !this.IsValid() || selected?.Id != state.Item.Id || !upvote.IsValid() ) return;

		Update( upvote, true, state.Item.VotesUp );
		Update( downvote, false, state.Item.VotesDown );
		voteMessage.Text = state.Error ?? "";
		voteMessage.Style.Display = state.Error is null ? DisplayMode.None : DisplayMode.Flex;

		void Update( PanelButton button, bool up, int count )
		{
			button.Text = count.ToMetric();
			button.Tooltip = up ? $"Vote up ({count:n0})" : $"Vote down ({count:n0})";
			button.Active = state.Current == up;
			button.Disabled = state.Busy;
		}
	}
}
