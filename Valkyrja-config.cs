using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Valkyrja.entities;

using guid = System.UInt64;

namespace Valkyrja.core
{
	/// <summary> The /config slash command - server configuration previously only available via the website. </summary>
	public partial class ValkyrjaClient
	{
		private const string ConfigCommandName = "config";
		private const string ConfigModalPrefix = "config:";
		private const string ConfigModalInputId = "value";
		private const int ConfigModalMaxLength = 4000;

		private enum ConfigKind
		{
			Bool,
			Number,
			TextChannel,
			CategoryChannel,
			Role,
			Color,
			Text,
			MultilineText,
			Regex
		}

		private enum ConfigTarget
		{
			ServerConfig,
			Localisation
		}

		private class ConfigSetting
		{
			/// <summary> Name shown to the user - the database column name, same as on the website. </summary>
			public string Key;
			public string Category;
			public ConfigKind Kind;
			public ConfigTarget Target = ConfigTarget.ServerConfig;
			public string Description;
			public PropertyInfo Property;

			public long Min = 0;
			public long Max = long.MaxValue;
			public int MaxLength = 0;
			public bool AllowEmpty = true;
			public int RegexOrLimit = 0;
			/// <summary> Additional validation of text values, returns an error message or null. </summary>
			public Func<string, string> Validate;
			/// <summary> Called after the new value was saved and applied to the in-memory Server.Config </summary>
			public Func<Server, ServerContext, Task> OnChanged;
			/// <summary> Run OnChanged in the background without holding up the reply. (Gets its own ServerContext.) </summary>
			public bool OnChangedInBackground = false;
		}

		private static readonly (string Name, string Description)[] ConfigCategories = {
			("basic", "Command prefix, notifications, temporary channels and other basics."),
			("antispam", "Antispam, anti-raid and link filters."),
			("moderation", "Operator, bans, mutes and slowmode."),
			("logging", "Log channels, alerts, join/leave messages and colours."),
			("verification", "New users, welcome messages and verification."),
			("social", "Karma, experience, profiles and memo."),
			("localisation", "Customise the bot's responses.")
		};

		private static readonly List<ConfigSetting> ConfigSettings = BuildConfigSettings();

		private static List<ConfigSetting> BuildConfigSettings()
		{
			List<ConfigSetting> settings = new List<ConfigSetting>();
			string category = "";

			ConfigSetting Add(string key, ConfigKind kind, string description)
			{
				ConfigSetting setting = new ConfigSetting(){Key = key, Category = category, Kind = kind, Description = description};
				settings.Add(setting);
				return setting;
			}

			void Bool(string key, string description) => Add(key, ConfigKind.Bool, description);
			void Channel(string key, string description) => Add(key, ConfigKind.TextChannel, description);
			void Role(string key, string description) => Add(key, ConfigKind.Role, description);
			void Color(string key, string description) => Add(key, ConfigKind.Color, description);
			void Number(string key, string description, long min = 0, long max = long.MaxValue)
			{
				ConfigSetting setting = Add(key, ConfigKind.Number, description);
				setting.Min = min;
				setting.Max = max;
			}
			void Text(string key, string description, int maxLength = 255, bool allowEmpty = true, Func<string, string> validate = null)
			{
				ConfigSetting setting = Add(key, ConfigKind.Text, description);
				setting.MaxLength = maxLength;
				setting.AllowEmpty = allowEmpty;
				setting.Validate = validate;
			}
			void Multiline(string key, string description, bool allowEmpty = true)
			{
				ConfigSetting setting = Add(key, ConfigKind.MultilineText, description);
				setting.AllowEmpty = allowEmpty;
			}
			void RegexSetting(string key, string description, int orLimit)
			{
				ConfigSetting setting = Add(key, ConfigKind.Regex, description);
				setting.RegexOrLimit = orLimit;
			}

			Func<Server, ServerContext, Task> rebuildRegexes = (server, _) => server.RebuildAlertRegexes();
			Func<Server, ServerContext, Task> setupMuteRole = (server, _) => server.SetupMuteRole(true);
			Func<Server, ServerContext, Task> reloadLocalisation = (server, dbContext) => {
				server.ReloadLocalisation(dbContext);
				return Task.CompletedTask;
			};

			category = "basic";
			Text("command_prefix", "Command prefix.", allowEmpty: false);
			Text("command_prefix_alt", "Alternative command prefix, used as well as the main one.");
			Bool("execute_on_edit", "Execute commands in edited messages.");
			Bool("nicknames", "Record nickname history.");
			Bool("ignore_bots", "Do not execute any commands issued by bots.");
			Bool("ignore_everyone", "Ignore @everyone mentions (strongly recommended).");
			Channel("notification_channelid", "Permission issues and other errors will be posted here.");
			Add("tempchannel_categoryid", ConfigKind.CategoryChannel, "Category for temporary voice channels.");
			Bool("tempchannel_giveadmin", "Give the creator of a temporary channel permissions to manage it.");
			Bool("tos", "Agree to storing End User data necessary for the configured functionality.");

			category = "antispam";
			Bool("antispam_ignore_members", "Members (as configured in roles) ignore antispam.");
			Number("antispam_tolerance", "Infractions tolerated before muting the user (0 to disable).");
			Number("antispam_mute_duration", "Duration of the antispam mute in minutes.");
			Number("antispam_tolerance_ban", "Infractions tolerated before banning the user (0 to disable).");
			Bool("antispam_username", "Ban users with invites or links in their username as they join.");
			Bool("antispam_joinrate_enabled", "Limit join-rate (anti-raid) by kicking users.");
			Bool("antispam_joinrate_ban", "Ban for 1h instead of kicking when the join-rate is exceeded.");
			Number("antispam_joinrate_count", "Join-rate: number of users...");
			Number("antispam_joinrate_seconds", "Join-rate: ...joining within this many seconds (max 300 recommended).");
			Bool("antispam_invites", "Remove messages containing Discord invites.");
			Bool("antispam_invites_ban", "Ban after too many removed invites.");
			Bool("antispam_duplicate", "Remove duplicate messages.");
			Bool("antispam_duplicate_multiuser", "Remove duplicate messages across multiple users.");
			Bool("antispam_duplicate_crossserver", "Remove duplicate messages across servers.");
			Bool("antispam_duplicate_ban", "Ban after too many removed duplicate messages.");
			Number("antispam_attachments_max", "Attachments to tolerate (requires duplicates, max 6).");
			Number("antispam_mentions_max", "Remove messages mentioning more than this many people (0 to disable).");
			Bool("antispam_mentions_ban", "Ban after too many removed mass-mentions.");
			Bool("antispam_mute", "Temporarily mute people who send too many messages too fast.");
			Bool("antispam_porn", "Remove known porn links.");
			Bool("antispam_links_youtube", "Remove YouTube links.");
			Bool("antispam_links_youtube_ban", "Ban after too many removed YouTube links.");
			Bool("antispam_links_twitch", "Remove Twitch links.");
			Bool("antispam_links_twitch_ban", "Ban after too many removed Twitch links.");
			Bool("antispam_links_hitbox", "Remove Hitbox and Smashcast links.");
			Bool("antispam_links_hitbox_ban", "Ban after too many removed Hitbox links.");
			Bool("antispam_links_beam", "Remove Beam and Mixer links.");
			Bool("antispam_links_beam_ban", "Ban after too many removed Beam links.");
			Bool("antispam_links_imgur", "Remove imgur, gfycat, giphy or tinypic links.");
			Bool("antispam_links_imgur_ban", "Ban after too many removed imgur-like links.");
			Bool("antispam_links_chan", "Remove all the Chan links (4chan, 8kun, ...)");
			Bool("antispam_links_chan_ban", "Ban after too many removed Chan links.");
			Bool("antispam_links_standard", "Remove all standard links (.com, .net, ...)");
			Bool("antispam_links_standard_ban", "Ban after too many removed standard links.");
			Bool("antispam_links_extended", "Remove extended links (anything.anything)");
			Bool("antispam_links_extended_ban", "Ban after too many removed extended links.");
			Bool("antispam_voice_switching", "Warn and ban people who spam-switch voice channels.");
			Channel("antispam_honeypot", "Ban anyone who posts any message in this channel.");

			category = "moderation";
			Role("operator_roleid", "Operator role - enables the !op command.");
			Bool("operator_enforce", "Require !op for moderation actions.");
			Text("ban_duration", "Default ban duration in 1d3h format, empty to disable.", validate: value =>
				string.IsNullOrEmpty(value) || Utils.GetTimespanFromString(value) != null ? null : "Use the `1d3h` format, for example `30d` or `12h`.");
			Number("ban_limit", "Max members kicked or banned by a single command (0 for unlimited).");
			Multiline("quickban_reason", "Reason PMed to users banned with !quickban.");
			Number("quickban_duration", "Duration of the !quickban in hours (0 for permanent).");
			Role("mute_roleid", "Role used to mute people, Valkyrja configures its permissions.");
			Channel("mute_ignore_channelid", "The muted role will not be configured in this channel.");
			foreach( ConfigSetting muteSetting in settings.Where(s => s.Key is "mute_roleid" or "mute_ignore_channelid") )
			{
				// Configuring channel permissions can take a while on large servers.
				muteSetting.OnChanged = setupMuteRole;
				muteSetting.OnChangedInBackground = true;
			}
			Bool("mute_context", "Include previous warnings in the chill-zone.");
			Multiline("mute_message", "Include this in the PM to the muted user.");
			Number("slowmode_default", "Default duration for the !slow command in seconds.", 0, 21600);

			category = "logging";
			Channel("mod_channelid", "Moderation log channel.");
			Bool("embed_modchannel", "Use embeds in the moderation log channel.");
			Bool("log_bans", "Log muted, kicked and banned users.");
			Color("color_modchannel", "Colour of mute, kick and ban log embeds.");
			Bool("log_warnings", "Log warnings (!addWarning and !issueWarning)");
			Color("color_logwarning", "Colour of warning log embeds.");
			Channel("alert_channelid", "Log messages matching the alert regex to this channel.");
			Color("color_alertchannel", "Colour of alert embeds.");
			Role("alert_role_mention", "Role mentioned with every alert.");
			RegexSetting("log_alert_regex", "Messages matching this regex are logged to the alert channel.", 30);
			RegexSetting("delete_alert_regex", "Messages matching this regex are deleted.", 20);
			Channel("log_channelid", "Log channel for edited/deleted messages and promotions.");
			Bool("embed_logchannel", "Use embeds in the log channel.");
			Bool("log_editedmessages", "Log edited messages.");
			Bool("log_deletedmessages", "Log deleted messages.");
			Color("color_logmessages", "Colour of edited/deleted message embeds.");
			Bool("log_promotions", "Log !join, !leave, !promote and !demote.");
			Color("color_logchannel", "Colour of promotion log embeds.");
			Channel("voice_channelid", "Voice activity log channel.");
			Bool("embed_voicechannel", "Use embeds in the voice activity log channel.");
			Color("color_voicechannel", "Colour of voice activity embeds.");
			Channel("activity_channelid", "User activity (join/leave) log channel.");
			Bool("embed_activitychannel", "Use embeds in the user activity log channel.");
			Color("color_activitychannel", "Colour of user activity embeds.");
			Bool("log_join", "Log users joining the server.");
			Multiline("log_message_join", "Join message, {0} is replaced by the username.");
			Bool("log_mention_join", "Mention users in the join message.");
			Bool("log_timestamp_join", "Display a timestamp in the join message.");
			Bool("log_leave", "Log users leaving the server.");
			Multiline("log_message_leave", "Leave message, {0} is replaced by the username.");
			Bool("log_mention_leave", "Mention users in the leave message.");
			Bool("log_timestamp_leave", "Display a timestamp in the leave message.");
			foreach( ConfigSetting regexSetting in settings.Where(s => s.Key is "alert_channelid" or "log_alert_regex" or "delete_alert_regex") )
				regexSetting.OnChanged = rebuildRegexes;

			category = "verification";
			Bool("welcome_pm", "PM the welcome message to users when they join.");
			Multiline("welcome_message", "Welcome message, {0} is replaced by the username.");
			Role("welcome_roleid", "Role assigned to users when they join.");
			Bool("ban_new_accounts", "Ban accounts younger than verify_accountage_days.");
			Bool("antispam_norole", "Kick users who do not get a role shortly after joining.");
			Number("antispam_norole_minutes", "Minutes before users without a role are kicked.", 5, 1380);
			Bool("antispam_norole_recent", "Only kick recently created accounts (see verify_accountage_days)");
			Bool("log_antispam_kick", "Log these kicks into the user activity log channel.");
			Bool("native_gating", "Assign the verify role after Discord's Membership Screening.");
			Bool("captcha", "Captcha verification via PM.");
			Bool("verify", "Find-a-code verification via PM.");
			Multiline("verify_message", "Rules or info included in the verification PM.", allowEmpty: false);
			Bool("verify_on_welcome", "Send the verification PM as soon as users join.");
			Channel("verify_channelid", "Notify users in this channel if the verification PM fails.");
			Bool("verify_accountage", "Automatically verify accounts older than verify_accountage_days.");
			Number("verify_accountage_days", "Account age in days.");
			Role("verify_roleid", "Role assigned to verified users.");
			Number("verify_karma", "Karma given to verified users (0 to disable).");
			Bool("stats", "Enable verification statistics.");

			category = "social";
			Bool("memo_enabled", "Enable !memo");
			Bool("profile_enabled", "Enable profiles.");
			Channel("profile_channelid", "Introduction channel for the !sendProfile command.");
			Role("exp_member_roleid", "Member role assigned after sending exp_member_messages messages.");
			Number("exp_member_messages", "Messages required for the member role (0 to disable).");
			Bool("exp_enabled", "Enable experience and levels.");
			Bool("exp_ignored_channels", "Apply ignored channels from the logging config.");
			Bool("exp_announce_levelup", "Announce level-up.");
			Number("base_exp_to_levelup", "Base experience value, higher means slower progression (default 10)");
			Number("exp_per_message", "Experience per message (default 1)");
			Number("exp_per_attachment", "Experience per image or attachment (default 3)");
			Number("exp_max_level", "Maximum level (0 to disable).");
			Bool("exp_cumulative_roles", "Keep the roles of all previous levels.");
			Bool("exp_advance_users", "Advance users' level to match their highest level role.");
			Number("karma_per_level", "Karma given every level-up (0 to disable).");
			Bool("karma_enabled", "Enable the karma system.");
			Text("karma_currency", "Karma currency, plural (also the command to check it)", allowEmpty: false);
			Text("karma_currency_singular", "Karma currency, singular.", allowEmpty: false);
			Text("karma_consume_command", "Command used to consume karma (if you aliased !nom)", allowEmpty: false);
			Text("karma_consume_verb", "Consume verb in past tense, used in response to !nom", allowEmpty: false);
			Number("karma_limit_mentions", "How many people can be thanked at once.");
			Number("karma_limit_minutes", "Thank-you cooldown in minutes.");
			Bool("karma_limit_response", "Tell people when they exceed this limit.");

			category = "localisation";
			ConfigSetting customLocalisation = Add("localisation_id", ConfigKind.Bool, "Use the custom strings below instead of the defaults.");
			customLocalisation.OnChanged = reloadLocalisation;

			// Resolve the ServerConfig properties by their column names.
			Dictionary<string, PropertyInfo> configProperties = GetColumnProperties(typeof(ServerConfig));
			foreach( ConfigSetting setting in settings )
			{
				if( !configProperties.TryGetValue(setting.Key, out setting.Property) )
					throw new InvalidOperationException($"/config: server_config has no column {setting.Key}");
			}

			// All the localisation strings.
			Localisation defaultLocalisation = new Localisation();
			foreach( KeyValuePair<string, PropertyInfo> pair in GetColumnProperties(typeof(Localisation)).Where(p => p.Value.PropertyType == typeof(string)) )
			{
				string defaultValue = pair.Value.GetValue(defaultLocalisation) as string ?? "";
				settings.Add(new ConfigSetting(){
					Key = pair.Key,
					Category = category,
					Kind = ConfigKind.MultilineText,
					Target = ConfigTarget.Localisation,
					Description = "Default: " + Regex.Replace(defaultValue, "\\s+", " "),
					Property = pair.Value,
					OnChanged = reloadLocalisation
				});
			}

			foreach( ConfigSetting setting in settings )
				ValidateSettingType(setting);

			return settings;
		}

		private static Dictionary<string, PropertyInfo> GetColumnProperties(Type type)
		{
			return type.GetProperties()
				.Select(p => (Property: p, Column: p.GetCustomAttribute<ColumnAttribute>()))
				.Where(p => p.Column != null && !string.IsNullOrEmpty(p.Column.Name))
				.ToDictionary(p => p.Column.Name, p => p.Property);
		}

		private static void ValidateSettingType(ConfigSetting setting)
		{
			Type type = setting.Property.PropertyType;
			bool valid = setting.Kind switch {
				ConfigKind.Bool => type == typeof(bool) || type == typeof(guid),
				ConfigKind.Number => type == typeof(int) || type == typeof(long),
				ConfigKind.TextChannel or ConfigKind.CategoryChannel or ConfigKind.Role => type == typeof(guid),
				ConfigKind.Color => type == typeof(uint),
				_ => type == typeof(string)
			};
			if( !valid )
				throw new InvalidOperationException($"/config: {setting.Key} of type {type.Name} can not be {setting.Kind}");
		}

		private static bool CanEditConfig(SocketGuild guild, IUser user)
		{
			return user is SocketGuildUser guildUser &&
			       (guild.OwnerId == guildUser.Id || guildUser.GuildPermissions.Administrator || guildUser.GuildPermissions.ManageGuild);
		}

// Command definition

		private static SlashCommandBuilder BuildConfigCommand()
		{
			SlashCommandBuilder command = new SlashCommandBuilder()
				.WithName(ConfigCommandName)
				.WithDescription("Configure Valkyrja for this server.")
				.WithDefaultMemberPermissions(GuildPermission.ManageGuild)
				.WithContextTypes(InteractionContextType.Guild)
				.WithNameLocalizations(new Dictionary<string, string>()).WithDescriptionLocalizations(new Dictionary<string, string>()); //D.NET bug #2453

			foreach( (string name, string description) in ConfigCategories )
			{
				List<ConfigKind> kinds = ConfigSettings.Where(s => s.Category == name).Select(s => s.Kind).Distinct().ToList();

				SlashCommandOptionBuilder setCommand = new SlashCommandOptionBuilder()
					.WithName("set").WithDescription("Change a setting.").WithType(ApplicationCommandOptionType.SubCommand)
					.AddOption(SettingOption());
				if( kinds.Contains(ConfigKind.Bool) )
					setCommand.AddOption("enabled", ApplicationCommandOptionType.Boolean, "Value for on/off settings.", isRequired: false);
				if( kinds.Contains(ConfigKind.Number) )
					setCommand.AddOption("number", ApplicationCommandOptionType.Integer, "Value for number settings.", isRequired: false, minValue: 0);
				if( kinds.Contains(ConfigKind.TextChannel) || kinds.Contains(ConfigKind.CategoryChannel) )
				{
					List<ChannelType> channelTypes = new List<ChannelType>();
					if( kinds.Contains(ConfigKind.TextChannel) )
						channelTypes.AddRange(new[]{ChannelType.Text, ChannelType.News});
					if( kinds.Contains(ConfigKind.CategoryChannel) )
						channelTypes.Add(ChannelType.Category);
					setCommand.AddOption("channel", ApplicationCommandOptionType.Channel, "Value for channel settings.", isRequired: false, channelTypes: channelTypes);
				}
				if( kinds.Contains(ConfigKind.Role) )
					setCommand.AddOption("role", ApplicationCommandOptionType.Role, "Value for role settings.", isRequired: false);
				if( kinds.Any(k => k is ConfigKind.Text or ConfigKind.Color or ConfigKind.MultilineText or ConfigKind.Regex) )
					setCommand.AddOption("text", ApplicationCommandOptionType.String, "Value for text settings. Leave empty for long texts to open an editor.", isRequired: false);
				if( kinds.Any(k => k is ConfigKind.TextChannel or ConfigKind.CategoryChannel or ConfigKind.Role or ConfigKind.Text or ConfigKind.MultilineText or ConfigKind.Regex) )
					setCommand.AddOption("clear", ApplicationCommandOptionType.Boolean, "Clear the value (unset channel or role, empty text)", isRequired: false);

				command.AddOption(new SlashCommandOptionBuilder()
					.WithName(name).WithDescription(description).WithType(ApplicationCommandOptionType.SubCommandGroup)
					.AddOption(new SlashCommandOptionBuilder().WithName("show").WithDescription("Show the current configuration.").WithType(ApplicationCommandOptionType.SubCommand))
					.AddOption(setCommand)
					.AddOption(new SlashCommandOptionBuilder().WithName("reset").WithDescription("Reset a setting to its default value.").WithType(ApplicationCommandOptionType.SubCommand)
						.AddOption(SettingOption())));
			}

			AddConfigListGroups(command);
			return command;

			static SlashCommandOptionBuilder SettingOption() => new SlashCommandOptionBuilder()
				.WithName("setting").WithDescription("The setting to change.").WithType(ApplicationCommandOptionType.String)
				.WithRequired(true).WithAutocomplete(true);
		}

// Interaction handlers

		private async Task HandleConfigCommand(SocketSlashCommand command)
		{
			if( !command.GuildId.HasValue || !this.Servers.TryGetValue(command.GuildId.Value, out Server server) )
			{
				await command.RespondAsync("This command can only be used in a server.", ephemeral: true);
				return;
			}
			if( !CanEditConfig(server.Guild, command.User) )
			{
				await command.RespondAsync("Only the server owner, or members with the Manage Server or Administrator permissions can configure the bot.", ephemeral: true);
				return;
			}

			SocketSlashCommandDataOption group = command.Data.Options.FirstOrDefault();
			SocketSlashCommandDataOption subcommand = group?.Options.FirstOrDefault();
			if( group == null || subcommand == null )
			{
				await command.RespondAsync("Unknown command.", ephemeral: true);
				return;
			}

			Dictionary<string, object> args = subcommand.Options.ToDictionary(o => o.Name, o => o.Value);
			if( IsConfigListGroup(group.Name) )
			{
				await HandleConfigListCommand(command, server, group.Name, subcommand.Name, args);
				return;
			}

			switch( subcommand.Name )
			{
				case "show":
					await command.DeferAsync(ephemeral: false);
					foreach( Embed embed in BuildConfigEmbeds(server, group.Name) )
						await command.FollowupAsync(embed: embed, ephemeral: false, allowedMentions: AllowedMentions.None);
					return;
				case "set":
				case "reset":
					break;
				default:
					await command.RespondAsync("Unknown command.", ephemeral: true);
					return;
			}

			string key = args.TryGetValue("setting", out object keyObject) ? (keyObject as string ?? "").Trim() : "";
			ConfigSetting setting = ConfigSettings.FirstOrDefault(s => s.Category == group.Name && s.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
			if( setting == null )
			{
				await command.RespondAsync($"Unknown setting `{key}` - please pick one of the suggestions.", ephemeral: true);
				return;
			}

			object newValue;
			if( subcommand.Name == "reset" )
			{
				newValue = setting.Property.GetValue(setting.Target == ConfigTarget.Localisation ? new Localisation() : new ServerConfig());
			}
			else
			{
				if( args.TryGetValue("clear", out object clear) && clear is true )
				{
					if( !TryGetClearedValue(setting, out newValue, out string clearError) )
					{
						await command.RespondAsync(clearError, ephemeral: true);
						return;
					}
				}
				else if( setting.Kind is ConfigKind.MultilineText or ConfigKind.Regex && !args.ContainsKey("text") )
				{
					await command.RespondWithModalAsync(BuildConfigModal(server, setting));
					return;
				}
				else if( !TryParseConfigValue(setting, args, server.Guild, out newValue, out string error) )
				{
					await command.RespondAsync(error, ephemeral: true);
					return;
				}
			}

			await command.DeferAsync(ephemeral: false);
			string response = await ApplyConfigValue(server, setting, newValue);
			await command.FollowupAsync(response, ephemeral: false, allowedMentions: AllowedMentions.None);
		}

		private async Task HandleConfigAutocomplete(SocketAutocompleteInteraction interaction)
		{
			if( interaction.Data.CommandName != ConfigCommandName )
				return;

			try
			{
				Server server = null;
				if( !interaction.GuildId.HasValue || !this.Servers.TryGetValue(interaction.GuildId.Value, out server) || !CanEditConfig(server.Guild, interaction.User) )
				{
					await interaction.RespondAsync(Enumerable.Empty<AutocompleteResult>());
					return;
				}

				string category = interaction.Data.Options.FirstOrDefault(o => o.Type == ApplicationCommandOptionType.SubCommandGroup)?.Name;
				string input = (interaction.Data.Current?.Value?.ToString() ?? "").Trim();
				if( interaction.Data.Current?.Name != "setting" )
				{
					await interaction.RespondAsync(GetConfigListAutocomplete(server, interaction, interaction.Data.Current?.Name, input));
					return;
				}

				IEnumerable<AutocompleteResult> results = ConfigSettings
					.Where(s => s.Category == category)
					.Where(s => string.IsNullOrEmpty(input) || s.Key.Contains(input, StringComparison.OrdinalIgnoreCase) || s.Description.Contains(input, StringComparison.OrdinalIgnoreCase))
					.OrderBy(s => s.Key.StartsWith(input, StringComparison.OrdinalIgnoreCase) ? 0 : s.Key.Contains(input, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
					.Take(25)
					.Select(s => new AutocompleteResult(Truncate($"{s.Key} = {FormatConfigValue(s, GetCurrentValue(server, s), server.Guild, true)} · {s.Description}", 100), s.Key));

				await interaction.RespondAsync(results);
			}
			catch( Exception e )
			{
				await LogException(e, "HandleConfigAutocomplete", interaction.GuildId ?? 0);
			}
		}

		private async Task HandleConfigModal(SocketModal modal)
		{
			if( modal.Data.CustomId.StartsWith(CustomCommandModalPrefix) )
			{
				try
				{
					await HandleCustomCommandModal(modal);
				}
				catch( Exception e )
				{
					await LogException(e, "HandleCustomCommandModal", modal.GuildId ?? 0);
				}
				return;
			}
			if( !modal.Data.CustomId.StartsWith(ConfigModalPrefix) )
				return;

			try
			{
				if( !modal.GuildId.HasValue || !this.Servers.TryGetValue(modal.GuildId.Value, out Server server) || !CanEditConfig(server.Guild, modal.User) )
				{
					await modal.RespondAsync("Only the server owner, or members with the Manage Server or Administrator permissions can configure the bot.", ephemeral: true);
					return;
				}

				string[] parts = modal.Data.CustomId.Substring(ConfigModalPrefix.Length).Split(':');
				ConfigSetting setting = parts.Length == 2 ? ConfigSettings.FirstOrDefault(s => s.Category == parts[0] && s.Key == parts[1]) : null;
				if( setting == null )
				{
					await modal.RespondAsync("Unknown setting.", ephemeral: true);
					return;
				}

				string value = modal.Data.Components.FirstOrDefault(c => c.CustomId == ConfigModalInputId)?.Value ?? "";
				string error = ValidateConfigText(setting, value);
				if( error != null )
				{
					await modal.RespondAsync(error, ephemeral: true);
					return;
				}

				await modal.DeferAsync(ephemeral: true);
				string response = await ApplyConfigValue(server, setting, value);
				await modal.FollowupAsync(response, ephemeral: true, allowedMentions: AllowedMentions.None);
			}
			catch( Exception e )
			{
				await LogException(e, "HandleConfigModal", modal.GuildId ?? 0);
			}
		}

		private static Modal BuildConfigModal(Server server, ConfigSetting setting)
		{
			string currentValue = GetCurrentValue(server, setting) as string ?? "";
			if( currentValue.Length > ConfigModalMaxLength )
				currentValue = null;

			return new ModalBuilder()
				.WithTitle(Truncate(setting.Key, 45))
				.WithCustomId($"{ConfigModalPrefix}{setting.Category}:{setting.Key}")
				.AddTextInput(Truncate(setting.Description, 45), ConfigModalInputId, TextInputStyle.Paragraph,
					maxLength: ConfigModalMaxLength, required: !setting.AllowEmpty, value: string.IsNullOrEmpty(currentValue) ? null : currentValue)
				.Build();
		}

// Values

		private static object GetCurrentValue(Server server, ConfigSetting setting)
		{
			// While custom localisation is disabled, server.Localisation holds the defaults currently in use.
			object target = setting.Target == ConfigTarget.Localisation ? server.Localisation : server.Config;
			return target == null ? null : setting.Property.GetValue(target);
		}

		private static bool TryGetClearedValue(ConfigSetting setting, out object value, out string error)
		{
			value = null;
			error = null;
			switch( setting.Kind )
			{
				case ConfigKind.TextChannel:
				case ConfigKind.CategoryChannel:
				case ConfigKind.Role:
					value = (guid)0;
					return true;
				case ConfigKind.Text:
				case ConfigKind.MultilineText:
				case ConfigKind.Regex:
					if( !setting.AllowEmpty )
					{
						error = $"`{setting.Key}` can not be empty.";
						return false;
					}
					value = "";
					return true;
				default:
					error = $"`{setting.Key}` can not be cleared, use `reset` to restore the default value.";
					return false;
			}
		}

		private static bool TryParseConfigValue(ConfigSetting setting, Dictionary<string, object> args, SocketGuild guild, out object value, out string error)
		{
			value = null;
			error = null;

			string optionName = setting.Kind switch {
				ConfigKind.Bool => "enabled",
				ConfigKind.Number => "number",
				ConfigKind.TextChannel or ConfigKind.CategoryChannel => "channel",
				ConfigKind.Role => "role",
				_ => "text"
			};
			if( !args.TryGetValue(optionName, out object arg) || arg == null )
			{
				error = $"`{setting.Key}` takes the `{optionName}` option.";
				return false;
			}

			switch( setting.Kind )
			{
				case ConfigKind.Bool:
					bool enabled = (bool)arg;
					value = setting.Property.PropertyType == typeof(guid) ? (guid)(enabled ? 1 : 0) : enabled;
					return true;

				case ConfigKind.Number:
					long number = Convert.ToInt64(arg);
					long max = setting.Property.PropertyType == typeof(int) ? Math.Min(setting.Max, int.MaxValue) : setting.Max;
					if( number < setting.Min || number > max )
					{
						error = number < setting.Min && max >= int.MaxValue ? $"`{setting.Key}` has to be at least `{setting.Min}`." : $"`{setting.Key}` has to be between `{setting.Min}` and `{max}`.";
						return false;
					}
					value = setting.Property.PropertyType == typeof(int) ? (object)(int)number : number;
					return true;

				case ConfigKind.TextChannel:
					if( arg is not SocketTextChannel textChannel || arg is SocketThreadChannel || textChannel.Guild.Id != guild.Id )
					{
						error = $"`{setting.Key}` has to be a text channel.";
						return false;
					}
					value = textChannel.Id;
					return true;

				case ConfigKind.CategoryChannel:
					if( arg is not SocketCategoryChannel categoryChannel || categoryChannel.Guild.Id != guild.Id )
					{
						error = $"`{setting.Key}` has to be a channel category.";
						return false;
					}
					value = categoryChannel.Id;
					return true;

				case ConfigKind.Role:
					if( arg is not IRole role || role.Guild.Id != guild.Id || role.Id == guild.Id )
					{
						error = $"`{setting.Key}` has to be a role other than @everyone.";
						return false;
					}
					value = role.Id;
					return true;

				case ConfigKind.Color:
					string hex = ((string)arg).Trim().TrimStart('#');
					if( !Regex.IsMatch(hex, "^([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$") )
					{
						error = $"`{setting.Key}` has to be a hex colour, for example `#ff00ff`.";
						return false;
					}
					if( hex.Length == 3 )
						hex = string.Concat(hex.Select(c => $"{c}{c}"));
					value = Convert.ToUInt32(hex, 16);
					return true;

				default:
					string text = (string)arg;
					error = ValidateConfigText(setting, text);
					value = text;
					return error == null;
			}
		}

		/// <returns> Error message, or null if the value is valid. </returns>
		private static string ValidateConfigText(ConfigSetting setting, string value)
		{
			if( string.IsNullOrWhiteSpace(value) )
				return setting.AllowEmpty ? null : $"`{setting.Key}` can not be empty.";
			if( setting.MaxLength > 0 && value.Length > setting.MaxLength )
				return $"`{setting.Key}` can be at most {setting.MaxLength} characters long.";

			if( setting.Kind == ConfigKind.Regex )
			{
				// Same as the website: count of | minus count of \
				int ors = value.Count(c => c == '|') - value.Count(c => c == '\\');
				if( ors > setting.RegexOrLimit )
					return $"`{setting.Key}` can have at most {setting.RegexOrLimit} ORs `|`, you have {ors}.";
				try
				{
					_ = new Regex($"({value})", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));
				}
				catch( ArgumentException e )
				{
					return $"`{setting.Key}` is not a valid regular expression: {e.Message}";
				}
			}

			return setting.Validate?.Invoke(value);
		}

		/// <summary> Save the value to the database and apply it to the running server. </summary>
		/// <returns> Response message. </returns>
		private async Task<string> ApplyConfigValue(Server server, ConfigSetting setting, object newValue)
		{
			object oldValue;
			try
			{
				using ServerContext dbContext = ServerContext.Create(this.DbConnectionString);

				object row;
				if( setting.Target == ConfigTarget.Localisation )
				{
					Localisation localisation = dbContext.Localisations.AsQueryable().FirstOrDefault(l => l.Id == server.Id);
					if( localisation == null )
					{
						localisation = new Localisation(){Id = server.Id};
						dbContext.Localisations.Add(localisation);
					}
					row = localisation;
				}
				else
				{
					ServerConfig config = dbContext.ServerConfigurations.AsQueryable().FirstOrDefault(c => c.ServerId == server.Id);
					if( config == null )
						return "I couldn't find the configuration of this server, please try again later.";
					row = config;
				}

				// Note that LastTouched is deliberately not updated, it would trigger the "Configuration reloaded" notification.
				oldValue = setting.Property.GetValue(row);
				setting.Property.SetValue(row, newValue);
				dbContext.SaveChanges();

				if( setting.Target == ConfigTarget.ServerConfig )
					setting.Property.SetValue(server.Config, newValue);

				if( setting.OnChanged != null && !setting.OnChangedInBackground )
					await setting.OnChanged(server, dbContext);
			}
			catch( Exception e )
			{
				await LogException(e, $"/config - failed to set {setting.Key}", server.Id);
				return "Something went wrong while saving the configuration, please try again later.";
			}

			if( setting.OnChanged != null && setting.OnChangedInBackground )
			{
				_ = Task.Run(async () => {
					try
					{
						using ServerContext dbContext = ServerContext.Create(this.DbConnectionString);
						await setting.OnChanged(server, dbContext);
					}
					catch( Exception e )
					{
						await LogException(e, $"/config - {setting.Key} changed", server.Id);
					}
				});
			}

			string oldString = FormatConfigValue(setting, oldValue, server.Guild, false);
			string newString = FormatConfigValue(setting, newValue, server.Guild, false);
			string response = $"`{setting.Key}`: {oldString} → {newString}";
			if( response.Length > GlobalConfig.MessageCharacterLimit )
				response = $"`{setting.Key}` was changed to:\n{newString}";
			if( setting.Target == ConfigTarget.Localisation && server.Config.LocalisationId == 0 )
				response += "\n_Custom localisation is disabled, enable it with `localisation_id` for this to take effect._";
			return response;
		}

		private static string FormatConfigValue(ConfigSetting setting, object value, SocketGuild guild, bool brief)
		{
			switch( setting.Kind )
			{
				case ConfigKind.Bool:
					return value is bool b ? (b ? "on" : "off") : value is guid g ? (g != 0 ? "on" : "off") : "off";
				case ConfigKind.Number:
					return Convert.ToString(value);
				case ConfigKind.TextChannel:
				case ConfigKind.CategoryChannel:
					guid channelId = value is guid c ? c : 0;
					if( channelId == 0 )
						return "not set";
					return brief ? "#" + (guild?.GetChannel(channelId)?.Name ?? channelId.ToString()) : $"<#{channelId}>";
				case ConfigKind.Role:
					guid roleId = value is guid r ? r : 0;
					if( roleId == 0 )
						return "not set";
					return brief ? "@" + (guild?.GetRole(roleId)?.Name ?? roleId.ToString()) : $"<@&{roleId}>";
				case ConfigKind.Color:
					return $"#{(value is uint color ? color : 0):x6}";
				default:
					string text = value as string;
					if( string.IsNullOrEmpty(text) )
						return "empty";
					if( brief )
						return Truncate(Regex.Replace(text, "\\s+", " "), 40);
					if( setting.Kind == ConfigKind.Text )
						return $"`{text.Replace("`", "'")}`";
					return $"```\n{Truncate(text.Replace("```", "'''"), 900)}\n```";
			}
		}

		private static List<Embed> BuildConfigEmbeds(Server server, string category)
		{
			string title = $"/config {category}";
			List<Embed> embeds = new List<Embed>();
			StringBuilder description = new StringBuilder();

			IEnumerable<ConfigSetting> settings = ConfigSettings.Where(s => s.Category == category);
			if( category == "localisation" && server.Config.LocalisationId == 0 )
			{
				description.AppendLine("Custom localisation is disabled, the defaults are used. Enable it with `localisation_id`.\n");
				settings = settings.Where(s => s.Target == ConfigTarget.ServerConfig);
			}

			foreach( ConfigSetting setting in settings )
			{
				string value = FormatConfigValue(setting, GetCurrentValue(server, setting), server.Guild, setting.Kind is ConfigKind.MultilineText or ConfigKind.Regex);
				string line = $"`{setting.Key}`: {value}\n";
				if( description.Length + line.Length > 4000 )
				{
					embeds.Add(new EmbedBuilder().WithTitle(title).WithDescription(description.ToString()).Build());
					description.Clear();
				}
				description.Append(line);
			}

			if( description.Length > 0 || embeds.Count == 0 )
				embeds.Add(new EmbedBuilder().WithTitle(title).WithDescription(description.Length > 0 ? description.ToString() : "Nothing to configure here yet.").Build());
			return embeds;
		}

		private static string Truncate(string text, int length)
		{
			if( string.IsNullOrEmpty(text) || text.Length <= length )
				return text ?? "";
			return text.Substring(0, length - 1) + "…";
		}
	}
}
