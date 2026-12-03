namespace Editor;

internal sealed partial class AssetCompilesWindow
{
	// The scene compiler window's look, so the editor's compile windows match
	const string Styles = """
		@keyframes asset-compiles-spin
		{
			0% { transform: rotate( 0deg ); }
			100% { transform: rotate( 360deg ); }
		}

		.asset-compiles
		{
			width: 100%; height: 100%; flex-direction: column; pointer-events: all;
			background-color: #25272b; color: #ebedf1; font-family: Segoe UI; font-size: 14px;

			.body
			{
				flex-grow: 1; min-height: 0;
			}
			.list
			{
				width: 340px; flex-shrink: 0; flex-direction: column; padding: 6px 0 12px; overflow-y: scroll;
				border-right: 1px solid #41444a;
				scrollbar-width: thin; scrollbar-color: #747b86 transparent;
			}
			.heading
			{
				padding: 12px 18px 6px; flex-shrink: 0;
				color: #8f97a3; font-size: 11px; font-weight: 600; text-transform: uppercase; letter-spacing: 1px;
			}
			.entry
			{
				align-items: center; gap: 12px; padding: 7px 18px; flex-shrink: 0; cursor: pointer;
				&:hover
				{
					background-color: #2f3238;
				}
				&.selected
				{
					background-color: #2c4a6e;
				}
			}
			.status-icon
			{
				width: 18px; font-size: 18px; flex-shrink: 0;
			}
			.compiled .status-icon
			{
				color: #7cc46a;
			}
			.failed .status-icon, .blocked .status-icon
			{
				color: #f0716b;
			}
			.spinner
			{
				width: 14px; height: 14px; margin: 2px; flex-shrink: 0; border-radius: 7px;
				border: 2px solid rgba( 82, 149, 222, 0.3 ); border-top-color: #5295de;
				animation: asset-compiles-spin 0.8s linear infinite;
			}
			.text
			{
				flex-direction: column; flex-grow: 1; min-width: 0; gap: 1px;
			}
			.name, .detail, .message
			{
				white-space: nowrap; overflow: hidden; text-overflow: ellipsis;
			}
			.detail, .meta, .path
			{
				font-size: 12px; color: #8f97a3;
			}
			.failed .detail, .blocked .detail
			{
				color: #e8857f;
			}
			.meta
			{
				flex-shrink: 0;
			}
			.details
			{
				flex-grow: 1; min-width: 0; flex-direction: column; padding: 18px 22px; gap: 12px;
			}
			.header
			{
				align-items: center; gap: 8px; flex-shrink: 0;
			}
			.titles
			{
				flex-direction: column; flex-grow: 1; min-width: 0; gap: 2px;
			}
			.title
			{
				font-size: 20px; font-weight: 600;
			}
			.summary
			{
				font-size: 13px; color: #b9c0ca; flex-shrink: 0;
				&.compiling
				{
					color: #6aa7ea;
				}
				&.compiled
				{
					color: #7cc46a;
				}
				&.failed, &.blocked
				{
					color: #f0716b;
				}
			}
			.headline
			{
				flex-shrink: 0; color: #ebedf1;
			}
			.problems
			{
				flex-direction: column; flex-shrink: 0; max-height: 160px; padding: 4px 0; overflow-y: scroll;
				border-radius: 4px; background-color: #2d3035;
				scrollbar-width: thin; scrollbar-color: #747b86 transparent;
			}
			.problem
			{
				gap: 12px; padding: 6px 12px; flex-shrink: 0;
				.location
				{
					font-family: Consolas; font-size: 12px; color: #8f97a3; flex-shrink: 0;
				}
				.message
				{
					font-size: 13px;
				}
				&.link
				{
					cursor: pointer;
					&:hover
					{
						background-color: #363a40;
					}
					.location
					{
						color: #6aa7ea;
					}
				}
			}
			.log
			{
				flex-grow: 1; min-height: 0; flex-direction: column; padding: 10px 12px; overflow: scroll;
				border-radius: 4px; background-color: #191b1e;
				scrollbar-width: thin; scrollbar-color: #747b86 transparent;

				// Unwrapped, so the marker under an error stays under the code it points at
				.line
				{
					font-family: Consolas; font-size: 12px; flex-shrink: 0; white-space: pre; color: #c8d1dc;
				}
			}
			.empty
			{
				margin: auto; color: #8f97a3; font-size: 13px;
			}
			.progress
			{
				display: none; height: 3px; flex-shrink: 0; background-color: #393c42;
				&.running
				{
					display: flex;
				}
				.progress-fill
				{
					height: 100%; background-color: #5295de;
				}
			}
			.footer
			{
				padding: 10px 18px; align-items: center; gap: 16px; flex-shrink: 0;
				background-color: #2d3035;
			}
			.status-message
			{
				color: #c4cbd5;
			}
			.button
			{
				align-items: center; justify-content: center; gap: 6px; padding: 6px 12px; flex-shrink: 0;
				border-radius: 4px; background-color: #41454c; cursor: pointer;
				&:hover
				{
					background-color: #51565f;
				}
				&.disabled
				{
					opacity: 0.45; pointer-events: none;
				}
			}
		}
		""";
}
