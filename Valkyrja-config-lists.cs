using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Valkyrja.entities;

using guid = System.UInt64;

namespace Valkyrja.core
{
	/// <summary> /config groups for the list-type configuration: roles, channels, custom commands and profile options. </summary>
	public partial class ValkyrjaClient
	{
		private const string CustomCommandModalPrefix = "config-cc:";

		private static readonly (string Name, string Description)[] ConfigListGroups = {
			("roles", "Role permission levels, public roles, role groups, level roles and reaction roles."),
			("channels", "Ignored and auto-announced channels."),
			("custom-commands", "Custom commands."),
			("profiles", "Profile fields.")
		};

		private static readonly Regex CustomCommandIdRegex = new Regex("^[a-zA-Z0-9_-]{1,127}$", RegexOptions.Compiled);
		private static readonly Regex ProfileOptionNameRegex = new Regex("^--?\\w{1,98}$", RegexOptions.Compiled);

		private class PendingCustomCommandEdit
		{
			public guid ServerId;
			public string CommandId;
			public bool? MentionsEnabled;
			public DateTime CreatedAt = DateTime.UtcNow;
		}

		/// <summary> Custom command edits waiting for their modal to be submitted, keyed by the modal custom id. </summary>
		private readonly ConcurrentDictionary<string, PendingCustomCommandEdit> PendingCustomCommandEdits = new ConcurrentDictionary<string, PendingCustomCommandEdit>();

		private static bool IsConfigListGroup(string name) => ConfigListGroups.Any(g => g.Name == name);

// Command definition

		private static void AddConfigListGroups(SlashCommandBuilder command)
		{
			SlashCommandOptionBuilder Group(string name) => new SlashCommandOptionBuilder()
				.WithName(name).WithDescription(ConfigListGroups.First(g => g.Name == name).Description).WithType(ApplicationCommandOptionType.SubCommandGroup)
				.AddOption(Sub("show", "Show the current configuration."));
			SlashCommandOptionBuilder Sub(string name, string description) => new SlashCommandOptionBuilder()
				.WithName(name).WithDescription(description).WithType(ApplicationCommandOptionType.SubCommand);
			SlashCommandOptionBuilder Option(string name, ApplicationCommandOptionType type, string description, bool required = true, bool autocomplete = false) => new SlashCommandOptionBuilder()
				.WithName(name).WithDescription(description).WithType(type).WithRequired(required).WithAutocomplete(autocomplete);
			SlashCommandOptionBuilder RoleOption() => Option("role", ApplicationCommandOptionType.Role, "The role.");
			SlashCommandOptionBuilder GroupOption(string description) => Option("group", ApplicationCommandOptionType.Integer, description, autocomplete: true).WithMinValue(0);

			SlashCommandOptionBuilder level = Option("level", ApplicationCommandOptionType.Integer, "Permission level.");
			foreach( RolePermissionLevel permissionLevel in Enum.GetValues<RolePermissionLevel>() )
				level.AddChoice(permissionLevel.ToString(), (int)permissionLevel);

			command.AddOption(Group("roles")
				.AddOption(Sub("permission", "Set the permission level of a role.").AddOption(RoleOption()).AddOption(level))
				.AddOption(Sub("public-group", "Put a public role into a role group.").AddOption(RoleOption()).AddOption(GroupOption("Role group, 0 to remove it from its group.")))
				.AddOption(Sub("antispam-ignore", "Antispam ignores members of this role.").AddOption(RoleOption())
					.AddOption(Option("enabled", ApplicationCommandOptionType.Boolean, "Ignore this role?")))
				.AddOption(Sub("persistence", "Keep this role when members leave and rejoin.").AddOption(RoleOption())
					.AddOption(Option("mode", ApplicationCommandOptionType.Integer, "Persistence mode.")
						.AddChoice("Off", (int)RolePersistenceMode.Off)
						.AddChoice("Persistent - give it back to members who had it", (int)RolePersistenceMode.Persistent)
						.AddChoice("Inverse - give it to everyone unless it was taken away", (int)RolePersistenceMode.Inverse)))
				.AddOption(Sub("persistence-promote", "Give a persistent role back on rejoin, or allow an inverse one - even for non-members.")
					.AddOption(Option("user", ApplicationCommandOptionType.User, "The user, or their ID if they are not in the server.")).AddOption(RoleOption()))
				.AddOption(Sub("persistence-demote", "Don't give a persistent role back, or deny an inverse one - even for non-members.")
					.AddOption(Option("user", ApplicationCommandOptionType.User, "The user, or their ID if they are not in the server.")).AddOption(RoleOption()))
				.AddOption(Sub("exp-level", "Assign this role at an experience level.").AddOption(RoleOption())
					.AddOption(Option("level", ApplicationCommandOptionType.Integer, "Level, 0 to disable.").WithMinValue(0)))
				.AddOption(Sub("remove", "Remove all configuration of a role.").AddOption(RoleOption()))
				.AddOption(Sub("group-set", "Create or change a role group.").AddOption(GroupOption("Role group number.").WithMinValue(1))
					.AddOption(Option("name", ApplicationCommandOptionType.String, "Name of the group.", false).WithMaxLength(250))
					.AddOption(Option("limit", ApplicationCommandOptionType.Integer, "How many roles of this group can a member have, 0 for any.", false).WithMinValue(0)))
				.AddOption(Sub("group-remove", "Remove a role group.").AddOption(GroupOption("Role group number.").WithMinValue(1)))
				.AddOption(Sub("reaction-add", "Assign a role by reacting to a message.")
					.AddOption(Option("message-id", ApplicationCommandOptionType.String, "ID of the message."))
					.AddOption(Option("emoji", ApplicationCommandOptionType.String, "The emoji to react with."))
					.AddOption(RoleOption()))
				.AddOption(Sub("reaction-remove", "Stop assigning a role by reaction.").AddOption(RoleOption())));

			command.AddOption(Group("channels")
				.AddOption(Sub("ignore", "Logging and antispam ignore this channel.")
					.AddOption(Option("channel", ApplicationCommandOptionType.Channel, "The channel.")
						.AddChannelType(ChannelType.Text).AddChannelType(ChannelType.News).AddChannelType(ChannelType.Voice).AddChannelType(ChannelType.Stage))
					.AddOption(Option("enabled", ApplicationCommandOptionType.Boolean, "Ignore this channel?")))
				.AddOption(Sub("auto-announce", "Automatically publish messages in this announcement channel.")
					.AddOption(Option("channel", ApplicationCommandOptionType.Channel, "The announcement channel.").AddChannelType(ChannelType.News))
					.AddOption(Option("enabled", ApplicationCommandOptionType.Boolean, "Auto-publish in this channel?"))));

			command.AddOption(Group("custom-commands")
				.AddOption(Sub("set", "Create or edit a custom command - opens an editor.")
					.AddOption(Option("command", ApplicationCommandOptionType.String, "Name of the command.", autocomplete: true).WithMaxLength(127))
					.AddOption(Option("mentions", ApplicationCommandOptionType.Boolean, "Allow the response to mention users and roles.", false)))
				.AddOption(Sub("remove", "Remove a custom command.")
					.AddOption(Option("command", ApplicationCommandOptionType.String, "Name of the command.", autocomplete: true))));

			command.AddOption(Group("profiles")
				.AddOption(Sub("set", "Create or change a profile field.")
					.AddOption(Option("option", ApplicationCommandOptionType.String, "The short parameter, e.g. -t", autocomplete: true).WithMaxLength(100))
					.AddOption(Option("alt", ApplicationCommandOptionType.String, "The long parameter, e.g. --twitter", false).WithMaxLength(100))
					.AddOption(Option("label", ApplicationCommandOptionType.String, "Title of the field displayed in profiles.", false).WithMaxLength(250))
					.AddOption(Option("order", ApplicationCommandOptionType.Integer, "Order of the field in profiles.", false))
					.AddOption(Option("inline", ApplicationCommandOptionType.Boolean, "Display the field inline.", false)))
				.AddOption(Sub("remove", "Remove a profile field.")
					.AddOption(Option("option", ApplicationCommandOptionType.String, "The short parameter, e.g. -t", autocomplete: true))));
		}

// Command handling

		private async Task HandleConfigListCommand(SocketSlashCommand command, Server server, string group, string subcommand, Dictionary<string, object> args)
		{
			if( group == "custom-commands" && subcommand == "set" )
			{
				await OpenCustomCommandModal(command, server, args);
				return;
			}

			if( subcommand == "show" )
			{
				await command.DeferAsync(ephemeral: true);
				foreach( Embed embed in BuildConfigListEmbeds(server, group) )
					await command.FollowupAsync(embed: embed, ephemeral: true, allowedMentions: AllowedMentions.None);
				return;
			}

			// Role changes are visible to everyone, errors and other groups only to the user.
			bool publicChanges = group == "roles";
			if( !publicChanges )
				await command.DeferAsync(ephemeral: true);

			Task<ConfigReply> work = Task.Run(async () => {
				try
				{
					using ServerContext dbContext = ServerContext.Create(this.DbConnectionString);
					return group switch {
						"roles" => ConfigureRole(server, dbContext, subcommand, args),
						"channels" => ConfigureChannel(server, dbContext, subcommand, args),
						"custom-commands" => RemoveCustomCommand(server, dbContext, args),
						"profiles" => ConfigureProfileOption(server, dbContext, subcommand, args),
						_ => "Unknown command."
					};
				}
				catch( Exception e )
				{
					await LogException(e, $"/config {group} {subcommand}", server.Id);
					return "Something went wrong while saving the configuration, please try again later.";
				}
			});

			if( !publicChanges )
			{
				await command.FollowupAsync((await work).Text, ephemeral: true, allowedMentions: AllowedMentions.None);
				return;
			}

			// The visibility of a deferred response can't be changed later, so respond directly if the change is quick enough (Discord allows 3 seconds).
			if( await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(2))) == work )
			{
				ConfigReply reply = await work;
				await command.RespondAsync(reply.Text, ephemeral: !reply.Changed, allowedMentions: AllowedMentions.None);
				return;
			}

			await command.DeferAsync(ephemeral: true);
			ConfigReply slowReply = await work;
			if( !slowReply.Changed )
			{
				await command.FollowupAsync(slowReply.Text, ephemeral: true, allowedMentions: AllowedMentions.None);
				return;
			}
			await command.ModifyOriginalResponseAsync(m => m.Content = "Saved.");
			await command.FollowupAsync(slowReply.Text, ephemeral: false, allowedMentions: AllowedMentions.None);
		}

		/// <summary> Text of a /config reply; Changed replies are shown to everyone where enabled, the rest (errors, no change) only to the user. </summary>
		private readonly struct ConfigReply
		{
			public readonly string Text;
			public readonly bool Changed;

			public ConfigReply(string text, bool changed)
			{
				this.Text = text;
				this.Changed = changed;
			}

			public static ConfigReply Done(string text) => new ConfigReply(text, true);
			public static implicit operator ConfigReply(string error) => new ConfigReply(error, false);
		}

		private static T GetArg<T>(Dictionary<string, object> args, string name, T defaultValue = default)
		{
			return args.TryGetValue(name, out object value) && value is T typed ? typed : defaultValue;
		}

		private static bool CanAssignRole(Server server, IRole role)
		{
			SocketGuildUser bot = server.Guild.CurrentUser;
			return !role.IsManaged && bot != null && bot.GuildPermissions.ManageRoles && bot.Hierarchy > role.Position;
		}

		private static string RoleAssignWarning(Server server, IRole role)
		{
			return CanAssignRole(server, role) ? "" : "\n⚠️ I can't assign this role - I need the Manage Roles permission, and my role has to be above it in the role list.";
		}

// Roles

		private static ConfigReply ConfigureRole(Server server, ServerContext dbContext, string subcommand, Dictionary<string, object> args)
		{
			switch( subcommand )
			{
				case "group-set":
					return SetRoleGroup(server, dbContext, args);
				case "group-remove":
					return RemoveRoleGroup(server, dbContext, args);
				case "reaction-add":
					return AddReactionRole(server, dbContext, args);
				case "reaction-remove":
					return RemoveReactionRole(server, dbContext, args);
				case "persistence-promote":
				case "persistence-demote":
					return SetUserPersistence(server, dbContext, args, subcommand == "persistence-promote");
			}

			IRole role = GetArg<IRole>(args, "role");
			if( role == null || role.Id == server.Id || role.Guild.Id != server.Id )
				return "Please pick a role other than @everyone.";

			RoleConfig roleConfig = dbContext.Roles.AsQueryable().FirstOrDefault(r => r.ServerId == server.Id && r.RoleId == role.Id);
			if( subcommand == "remove" )
			{
				if( roleConfig == null )
					return $"<@&{role.Id}> is not configured.";
				dbContext.Roles.Remove(roleConfig);
				dbContext.SaveChanges();
				server.ReloadRoles(dbContext);
				return ConfigReply.Done($"All configuration of <@&{role.Id}> was removed.");
			}

			if( roleConfig == null )
			{
				roleConfig = new RoleConfig(){ServerId = server.Id, RoleId = role.Id};
				dbContext.Roles.Add(roleConfig);
			}

			string change;
			bool needsAssign = false;
			switch( subcommand )
			{
				case "permission":
					RolePermissionLevel level = (RolePermissionLevel)GetArg<long>(args, "level");
					if( !Enum.IsDefined(level) )
						return "Unknown permission level.";
					roleConfig.PermissionLevel = level;
					change = $"permission level is now `{level}`";
					needsAssign = level is RolePermissionLevel.Public or RolePermissionLevel.Member;
					if( level == RolePermissionLevel.Public )
						change += $"\n_Use `/config roles public-group` to put it into a role group._";
					break;
				case "public-group":
					long groupId = GetArg<long>(args, "group");
					if( groupId < 0 )
						return "Role group has to be 0 or more.";
					if( groupId != 0 && !dbContext.PublicRoleGroups.AsQueryable().Any(g => g.ServerId == server.Id && g.GroupId == groupId) )
						return $"Role group `{groupId}` does not exist, create it first with `/config roles group-set`.";
					roleConfig.PublicRoleGroupId = groupId;
					change = groupId == 0 ? "removed from its role group" : $"is now in role group `{groupId}`";
					if( roleConfig.PermissionLevel != RolePermissionLevel.Public )
						change += "\n_Note that it is not a Public role, set its permission level with `/config roles permission`._";
					break;
				case "antispam-ignore":
					roleConfig.AntispamIgnored = GetArg<bool>(args, "enabled");
					change = roleConfig.AntispamIgnored ? "is now ignored by antispam" : "is no longer ignored by antispam";
					break;
				case "persistence":
					RolePersistenceMode mode = (RolePersistenceMode)GetArg<long>(args, "mode");
					if( !Enum.IsDefined(mode) )
						return "Unknown persistence mode.";
					string error = SetRolePersistence(server, dbContext, role, roleConfig, mode, out change);
					if( error != null )
						return error;
					needsAssign = mode != RolePersistenceMode.Off;
					break;
				case "exp-level":
					long expLevel = GetArg<long>(args, "level");
					if( expLevel < 0 )
						return "Level has to be 0 or more.";
					roleConfig.ExpLevel = expLevel;
					change = expLevel == 0 ? "is no longer assigned by level" : $"is now assigned at level `{expLevel}`";
					needsAssign = expLevel > 0;
					break;
				default:
					return "Unknown command.";
			}

			dbContext.SaveChanges();
			server.ReloadRoles(dbContext);
			return ConfigReply.Done($"<@&{role.Id}> {change}" + (needsAssign ? RoleAssignWarning(server, role) : ""));
		}

		private enum RolePersistenceMode
		{
			Off = 0,
			Persistent = 1,
			Inverse = 2
		}

		/// <summary> Persistence flags are bit indices into UserData.PersistenceFlags, unique per server. 0 means disabled.
		/// UserData shifts an Int32, so only 1-30 are safe to use. </summary>
		private const int MaxPersistenceFlag = 30;

		/// <returns>Error message, or null on success.</returns>
		private static string SetRolePersistence(Server server, ServerContext dbContext, IRole role, RoleConfig roleConfig, RolePersistenceMode mode, out string change)
		{
			change = null;
			bool inverse = mode == RolePersistenceMode.Inverse;

			if( mode == RolePersistenceMode.Off )
			{
				roleConfig.PersistenceUserFlag = 0;
				roleConfig.InversePersistence = false;
				change = "is no longer persistent";
				return null;
			}

			// Allocate a new flag, or start over when the mode changes - the meaning of the users' bit flips between the modes.
			if( roleConfig.PersistenceUserFlag <= 0 || roleConfig.PersistenceUserFlag > MaxPersistenceFlag || roleConfig.InversePersistence != inverse )
			{
				if( roleConfig.PersistenceUserFlag <= 0 || roleConfig.PersistenceUserFlag > MaxPersistenceFlag )
				{
					HashSet<long> usedFlags = dbContext.Roles.AsQueryable()
						.Where(r => r.ServerId == server.Id && r.RoleId != role.Id && r.PersistenceUserFlag > 0)
						.Select(r => r.PersistenceUserFlag).ToHashSet();
					long flag = Enumerable.Range(1, MaxPersistenceFlag).Select(f => (long)f).FirstOrDefault(f => !usedFlags.Contains(f));
					if( flag == 0 )
						return $"There can be at most {MaxPersistenceFlag} persistent roles, turn persistence off for another role first.";
					roleConfig.PersistenceUserFlag = flag;
				}

				// Clear leftovers of a previous role that used this flag, or of the previous mode.
				Int64 clearBit = 1 << (int)roleConfig.PersistenceUserFlag;
				dbContext.UserDatabase.AsQueryable()
					.Where(u => u.ServerId == server.Id && (u.PersistenceFlags & clearBit) != 0)
					.ExecuteUpdate(u => u.SetProperty(d => d.PersistenceFlags, d => d.PersistenceFlags & ~clearBit));
				roleConfig.InversePersistence = inverse;
			}

			if( inverse )
			{
				change = "is now inversely persistent - it will be given to everyone who joins, except those who had it taken away with `demote` or `unverify`";
				return null;
			}

			// Remember the members who have the role right now, so that they get it back.
			List<guid> memberIds = server.Guild.GetRole(role.Id)?.Members.Select(m => m.Id).ToList() ?? new List<guid>();
			foreach( guid[] chunk in memberIds.Chunk(1000) )
			{
				Dictionary<guid, UserData> existing = dbContext.UserDatabase.AsQueryable()
					.Where(u => u.ServerId == server.Id && chunk.Contains(u.UserId))
					.ToDictionary(u => u.UserId);
				foreach( guid userId in chunk )
				{
					if( !existing.TryGetValue(userId, out UserData userData) )
					{
						userData = new UserData(){ServerId = server.Id, UserId = userId};
						dbContext.UserDatabase.Add(userData);
					}
					userData.AssignPersistence(roleConfig);
				}
			}

			change = $"is now persistent - members who leave with it will get it back when they rejoin ({memberIds.Count} current members remembered). `promote` and `demote` keep it up to date";
			return null;
		}

		/// <summary> Same persistence change as !promote / !demote make, without touching the member's current roles. </summary>
		private static ConfigReply SetUserPersistence(Server server, ServerContext dbContext, Dictionary<string, object> args, bool promote)
		{
			IUser user = GetArg<IUser>(args, "user");
			IRole role = GetArg<IRole>(args, "role");
			if( user == null )
				return "User not found.";
			if( role == null || role.Id == server.Id || role.Guild.Id != server.Id )
				return "Please pick a role other than @everyone.";

			RoleConfig roleConfig = dbContext.Roles.AsQueryable().FirstOrDefault(r => r.ServerId == server.Id && r.RoleId == role.Id);
			if( roleConfig == null || roleConfig.PersistenceUserFlag <= 0 )
				return $"<@&{role.Id}> is not persistent, set it up with `/config roles persistence` first.";

			UserData userData = dbContext.GetOrAddUser(server.Id, user.Id);
			bool wasAllowed = userData.IsAllowedRole(roleConfig);
			if( promote )
				userData.AssignPersistence(roleConfig);
			else
				userData.RemovePersistence(roleConfig);
			dbContext.SaveChanges();

			string state = (roleConfig.InversePersistence, promote) switch {
				(false, true) => "will get it back when they rejoin",
				(false, false) => "will not get it back when they rejoin",
				(true, true) => "is allowed to have it again and will get it when they join",
				(true, false) => "is denied it and will not get it when they join"
			};
			string response = $"<@{user.Id}> {state} - <@&{role.Id}>" + (wasAllowed == promote ? " _(no change)_" : "");

			SocketGuildUser member = server.Guild.GetUser(user.Id);
			if( member != null && member.Roles.Any(r => r.Id == role.Id) != promote )
			{
				string roleCommand = server.Config.CommandPrefix + (promote ? "promote" : "demote");
				response += $"\n_Their current roles were not changed, use `{roleCommand}` for that._";
			}
			return new ConfigReply(response, wasAllowed != promote);
		}

		private static ConfigReply SetRoleGroup(Server server, ServerContext dbContext, Dictionary<string, object> args)
		{
			long groupId = GetArg<long>(args, "group");
			if( groupId < 1 )
				return "Role group number has to be 1 or more.";

			RoleGroupConfig group = dbContext.PublicRoleGroups.AsQueryable().FirstOrDefault(g => g.ServerId == server.Id && g.GroupId == groupId);
			bool created = group == null;
			if( created )
			{
				group = new RoleGroupConfig(){ServerId = server.Id, GroupId = groupId};
				dbContext.PublicRoleGroups.Add(group);
			}

			if( args.TryGetValue("name", out object name) )
				group.Name = (name as string ?? "").Trim();
			if( args.TryGetValue("limit", out object limit) )
			{
				long roleLimit = Convert.ToInt64(limit);
				if( roleLimit < 0 )
					return "Limit has to be 0 or more.";
				group.RoleLimit = roleLimit;
			}

			dbContext.SaveChanges();
			string limitString = group.RoleLimit == 0 ? "any number of roles" : $"up to {group.RoleLimit} role{(group.RoleLimit == 1 ? "" : "s")}";
			return ConfigReply.Done($"Role group `{groupId}` _{(string.IsNullOrEmpty(group.Name) ? "(no name)" : group.Name)}_ {(created ? "created" : "updated")} - members can have {limitString} from it." +
			       (created ? "\n_Add public roles to it with `/config roles public-group`._" : ""));
		}

		private static ConfigReply RemoveRoleGroup(Server server, ServerContext dbContext, Dictionary<string, object> args)
		{
			long groupId = GetArg<long>(args, "group");
			RoleGroupConfig group = dbContext.PublicRoleGroups.AsQueryable().FirstOrDefault(g => g.ServerId == server.Id && g.GroupId == groupId);
			if( group == null )
				return $"Role group `{groupId}` does not exist.";

			dbContext.PublicRoleGroups.Remove(group);
			dbContext.SaveChanges();

			int roleCount = dbContext.Roles.AsQueryable().Count(r => r.ServerId == server.Id && r.PublicRoleGroupId == groupId);
			return ConfigReply.Done($"Role group `{groupId}` was removed." +
			       (roleCount > 0 ? $"\n_{roleCount} role{(roleCount == 1 ? " is" : "s are")} still in this group and will behave as a group with limit 1 - move them with `/config roles public-group`._" : ""));
		}

		private static ConfigReply AddReactionRole(Server server, ServerContext dbContext, Dictionary<string, object> args)
		{
			if( !guid.TryParse(GetArg<string>(args, "message-id", "").Trim(), out guid messageId) || messageId == 0 )
				return "Invalid message ID - enable developer mode in Discord, then right-click the message and Copy Message ID.";

			string emoji = GetArg<string>(args, "emoji", "").Trim();
			// Reactions are matched by the emote name, which for custom emotes is the name without the colons and ID.
			if( Emote.TryParse(emoji, out Emote emote) )
				emoji = emote.Name;
			if( string.IsNullOrEmpty(emoji) || emoji.Length > 255 )
				return "Invalid emoji.";

			IRole role = GetArg<IRole>(args, "role");
			if( role == null || role.Id == server.Id || role.Guild.Id != server.Id )
				return "Please pick a role other than @everyone.";

			// A role can only be assigned by one reaction.
			ReactionAssignedRole reactionRole = dbContext.ReactionAssignedRoles.AsQueryable().FirstOrDefault(r => r.RoleId == role.Id);
			if( reactionRole != null && reactionRole.ServerId != server.Id )
				return "This role is already configured elsewhere.";
			string replaced = "";
			if( reactionRole == null )
			{
				reactionRole = new ReactionAssignedRole(){ServerId = server.Id, RoleId = role.Id};
				dbContext.ReactionAssignedRoles.Add(reactionRole);
			}
			else
			{
				replaced = $"\n_This replaced the previous {reactionRole.Emoji} reaction on message `{reactionRole.MessageId}`._";
			}
			reactionRole.MessageId = messageId;
			reactionRole.Emoji = emoji;

			dbContext.SaveChanges();
			server.ReloadReactionRoles(dbContext);
			return ConfigReply.Done($"Reacting with {emoji} on message `{messageId}` now assigns <@&{role.Id}>.{replaced}\n_Add the reaction to the message yourself, so that members can click it._" + RoleAssignWarning(server, role));
		}

		private static ConfigReply RemoveReactionRole(Server server, ServerContext dbContext, Dictionary<string, object> args)
		{
			IRole role = GetArg<IRole>(args, "role");
			ReactionAssignedRole reactionRole = role == null ? null : dbContext.ReactionAssignedRoles.AsQueryable().FirstOrDefault(r => r.ServerId == server.Id && r.RoleId == role.Id);
			if( reactionRole == null )
				return "This role is not assigned by any reaction.";

			dbContext.ReactionAssignedRoles.Remove(reactionRole);
			dbContext.SaveChanges();
			server.ReloadReactionRoles(dbContext);
			return ConfigReply.Done($"<@&{role.Id}> is no longer assigned by the {reactionRole.Emoji} reaction on message `{reactionRole.MessageId}`.");
		}

// Channels

		private static string ConfigureChannel(Server server, ServerContext dbContext, string subcommand, Dictionary<string, object> args)
		{
			SocketGuildChannel channel = GetArg<SocketGuildChannel>(args, "channel");
			if( channel == null || channel.Guild.Id != server.Id )
				return "Please pick a channel of this server.";
			if( subcommand == "auto-announce" && channel is not SocketNewsChannel )
				return "Only announcement channels can be auto-published.";

			bool enabled = GetArg<bool>(args, "enabled");
			ChannelConfig channelConfig = dbContext.Channels.AsQueryable().FirstOrDefault(c => c.ServerId == server.Id && c.ChannelId == channel.Id);
			if( channelConfig == null )
			{
				channelConfig = new ChannelConfig(){ServerId = server.Id, ChannelId = channel.Id};
				dbContext.Channels.Add(channelConfig);
			}

			string change;
			switch( subcommand )
			{
				case "ignore":
					channelConfig.Ignored = enabled;
					change = enabled ? "is now ignored by logging and antispam" : "is no longer ignored by logging and antispam";
					break;
				case "auto-announce":
					channelConfig.AutoAnnounce = enabled;
					change = enabled ? "will be auto-published" : "will no longer be auto-published";
					if( enabled && !(server.Guild.CurrentUser?.GetPermissions(channel).ManageMessages ?? false) )
						change += "\n⚠️ I need the Send Messages and Manage Messages permissions in that channel.";
					break;
				default:
					return "Unknown command.";
			}

			dbContext.SaveChanges();
			server.ReloadChannels(dbContext);
			return $"<#{channel.Id}> {change}";
		}

// Custom commands

		private async Task OpenCustomCommandModal(SocketSlashCommand command, Server server, Dictionary<string, object> args)
		{
			string commandId = GetArg<string>(args, "command", "").Trim();
			if( commandId.StartsWith(server.Config.CommandPrefix) && !string.IsNullOrEmpty(server.Config.CommandPrefix) )
				commandId = commandId.Substring(server.Config.CommandPrefix.Length);
			if( !CustomCommandIdRegex.IsMatch(commandId) )
			{
				await command.RespondAsync("Command names can only contain letters, numbers, `-` and `_`, up to 127 characters.", ephemeral: true);
				return;
			}

			server.CustomCommands.TryGetValue(commandId.ToLower(), out CustomCommand existing);
			if( existing == null )
			{
				if( server.Commands.ContainsKey(commandId.ToLower()) )
				{
					await command.RespondAsync($"`{commandId}` is a built-in command, please pick a different name.", ephemeral: true);
					return;
				}
				if( server.CustomAliases.ContainsKey(commandId.ToLower()) )
				{
					await command.RespondAsync($"`{commandId}` is already an alias, please pick a different name.", ephemeral: true);
					return;
				}
			}

			// Forget editors that were never submitted.
			foreach( KeyValuePair<string, PendingCustomCommandEdit> pair in this.PendingCustomCommandEdits.Where(p => p.Value.CreatedAt < DateTime.UtcNow.AddHours(-1)).ToList() )
				this.PendingCustomCommandEdits.TryRemove(pair.Key, out _);

			string customId = CustomCommandModalPrefix + command.Id;
			this.PendingCustomCommandEdits[customId] = new PendingCustomCommandEdit(){
				ServerId = server.Id,
				CommandId = existing?.CommandId ?? commandId,
				MentionsEnabled = args.TryGetValue("mentions", out object mentions) ? mentions as bool? : null
			};

			string response = existing?.Response;
			string description = existing?.Description;
			Modal modal = new ModalBuilder()
				.WithTitle(Truncate($"{(existing == null ? "New" : "Edit")} command {server.Config.CommandPrefix}{existing?.CommandId ?? commandId}", 45))
				.WithCustomId(customId)
				.AddTextInput("Response", "response", TextInputStyle.Paragraph, maxLength: ConfigModalMaxLength, required: true,
					value: string.IsNullOrEmpty(response) || response.Length > ConfigModalMaxLength ? null : response)
				.AddTextInput("Description (shown in help)", "description", TextInputStyle.Paragraph, maxLength: 1000, required: false,
					value: string.IsNullOrEmpty(description) || description.Length > 1000 ? null : description)
				.Build();
			await command.RespondWithModalAsync(modal);
		}

		private async Task HandleCustomCommandModal(SocketModal modal)
		{
			if( !this.PendingCustomCommandEdits.TryRemove(modal.Data.CustomId, out PendingCustomCommandEdit pending) )
			{
				await modal.RespondAsync("This editor has expired, please use the command again.", ephemeral: true);
				return;
			}
			if( !modal.GuildId.HasValue || modal.GuildId.Value != pending.ServerId || !this.Servers.TryGetValue(modal.GuildId.Value, out Server server) || !CanEditConfig(server.Guild, modal.User) )
			{
				await modal.RespondAsync("Only the server owner, or members with the Manage Server or Administrator permissions can configure the bot.", ephemeral: true);
				return;
			}

			string response = modal.Data.Components.FirstOrDefault(c => c.CustomId == "response")?.Value ?? "";
			string description = modal.Data.Components.FirstOrDefault(c => c.CustomId == "description")?.Value ?? "";
			if( string.IsNullOrWhiteSpace(response) )
			{
				await modal.RespondAsync("The response can not be empty.", ephemeral: true);
				return;
			}

			await modal.DeferAsync(ephemeral: true);
			string reply;
			try
			{
				using ServerContext dbContext = ServerContext.Create(this.DbConnectionString);
				string lowerId = pending.CommandId.ToLower();
				CustomCommand customCommand = dbContext.CustomCommands.AsQueryable().FirstOrDefault(c => c.ServerId == server.Id && c.CommandId.ToLower() == lowerId);
				bool created = customCommand == null;
				if( created )
				{
					customCommand = new CustomCommand(){ServerId = server.Id, CommandId = pending.CommandId, MentionsEnabled = false};
					dbContext.CustomCommands.Add(customCommand);
				}

				customCommand.Response = response;
				customCommand.Description = description;
				if( pending.MentionsEnabled.HasValue )
					customCommand.MentionsEnabled = pending.MentionsEnabled.Value;

				dbContext.SaveChanges();
				server.ReloadCustomCommands(dbContext);
				reply = $"Custom command `{server.Config.CommandPrefix}{customCommand.CommandId}` {(created ? "created" : "saved")}" +
				        (customCommand.MentionsEnabled ? " (mentions enabled)." : ".");
			}
			catch( Exception e )
			{
				await LogException(e, "/config custom-commands set", server.Id);
				reply = "Something went wrong while saving the custom command, please try again later.";
			}

			await modal.FollowupAsync(reply, ephemeral: true, allowedMentions: AllowedMentions.None);
		}

		private static string RemoveCustomCommand(Server server, ServerContext dbContext, Dictionary<string, object> args)
		{
			string lowerId = GetArg<string>(args, "command", "").Trim().ToLower();
			if( !string.IsNullOrEmpty(server.Config.CommandPrefix) && lowerId.StartsWith(server.Config.CommandPrefix.ToLower()) && !server.CustomCommands.ContainsKey(lowerId) )
				lowerId = lowerId.Substring(server.Config.CommandPrefix.Length);

			CustomCommand customCommand = dbContext.CustomCommands.AsQueryable().FirstOrDefault(c => c.ServerId == server.Id && c.CommandId.ToLower() == lowerId);
			if( customCommand == null )
				return $"Custom command `{lowerId}` does not exist.";

			dbContext.CustomCommands.Remove(customCommand);
			dbContext.SaveChanges();
			server.ReloadCustomCommands(dbContext);
			return $"Custom command `{server.Config.CommandPrefix}{customCommand.CommandId}` was removed.";
		}

// Profile options

		private static string ConfigureProfileOption(Server server, ServerContext dbContext, string subcommand, Dictionary<string, object> args)
		{
			string optionName = GetArg<string>(args, "option", "").Trim();
			ProfileOption option = dbContext.ProfileOptions.AsQueryable().FirstOrDefault(o => o.ServerId == server.Id && o.Option == optionName);

			if( subcommand == "remove" )
			{
				if( option == null )
					return $"Profile field `{optionName}` does not exist.";
				dbContext.ProfileOptions.Remove(option);
				dbContext.SaveChanges();
				return $"Profile field `{option.Option}` / `{option.OptionAlt}` _{option.Label}_ was removed.";
			}

			if( !ProfileOptionNameRegex.IsMatch(optionName) )
				return "The option has to be a parameter such as `-t` or `--twitter`.";

			bool created = option == null;
			string alt = GetArg<string>(args, "alt")?.Trim();
			string label = GetArg<string>(args, "label")?.Trim();
			if( created && (string.IsNullOrEmpty(alt) || string.IsNullOrEmpty(label)) )
				return $"`{optionName}` is a new profile field, please also provide the `alt` and `label` options.";

			List<ProfileOption> otherOptions = dbContext.ProfileOptions.AsQueryable().Where(o => o.ServerId == server.Id && o.Option != optionName).ToList();
			if( otherOptions.Any(o => o.OptionAlt == optionName) )
				return $"`{optionName}` is already used by another profile field.";

			if( alt != null )
			{
				if( !ProfileOptionNameRegex.IsMatch(alt) )
					return "The alt has to be a parameter such as `-t` or `--twitter`.";
				if( alt == optionName || otherOptions.Any(o => o.Option == alt || o.OptionAlt == alt) )
					return $"`{alt}` is already used by another profile field.";
			}
			if( label != null && label.Length == 0 )
				return "The label can not be empty.";

			if( created )
			{
				option = new ProfileOption(){
					ServerId = server.Id,
					Option = optionName,
					Order = otherOptions.Any() ? otherOptions.Max(o => o.Order) + 1 : 1
				};
				dbContext.ProfileOptions.Add(option);
			}

			if( alt != null )
				option.OptionAlt = alt;
			if( label != null )
				option.Label = label;
			if( args.TryGetValue("order", out object order) )
				option.Order = Convert.ToInt64(order);
			if( args.TryGetValue("inline", out object inline) && inline is bool isInline )
				option.IsInline = isInline;

			dbContext.SaveChanges();
			return $"Profile field {(created ? "created" : "updated")}: {FormatProfileOption(option)}" +
			       (server.Config.ProfileEnabled ? "" : "\n_Profiles are disabled, enable them with `/config social set setting:profile_enabled`._");
		}

		private static string FormatProfileOption(ProfileOption option)
		{
			return $"`{option.Order}.` `{option.Option}` / `{option.OptionAlt}` _{option.Label}_{(option.IsInline ? " (inline)" : "")}";
		}

// Show

		private List<Embed> BuildConfigListEmbeds(Server server, string group)
		{
			List<(string Section, List<string> Lines)> sections = new List<(string, List<string>)>();
			using ServerContext dbContext = ServerContext.Create(this.DbConnectionString);

			switch( group )
			{
				case "roles":
					sections.Add(("Roles", server.Roles.Values
						.Where(r => r.PermissionLevel != RolePermissionLevel.None || r.PublicRoleGroupId != 0 || r.AntispamIgnored || r.ExpLevel != 0 || r.PersistenceUserFlag > 0)
						.OrderByDescending(r => r.PermissionLevel).ThenBy(r => r.PublicRoleGroupId).ThenBy(r => r.ExpLevel)
						.Select(r => {
							List<string> flags = new List<string>();
							if( r.PermissionLevel != RolePermissionLevel.None )
								flags.Add(r.PermissionLevel.ToString());
							if( r.PublicRoleGroupId != 0 )
								flags.Add($"group {r.PublicRoleGroupId}");
							if( r.ExpLevel != 0 )
								flags.Add($"level {r.ExpLevel}");
							if( r.AntispamIgnored )
								flags.Add("antispam ignored");
							if( r.PersistenceUserFlag > 0 )
								flags.Add(r.InversePersistence ? "inverse persistence" : "persistent");
							string roleName = server.Guild.GetRole(r.RoleId) != null ? $"<@&{r.RoleId}>" : $"_deleted role_ `{r.RoleId}`";
							return $"{roleName} · {string.Join(" · ", flags)}";
						}).ToList()));

					List<RoleConfig> publicRoles = server.Roles.Values.ToList();
					sections.Add(("Role groups", dbContext.PublicRoleGroups.AsQueryable().Where(g => g.ServerId == server.Id).AsEnumerable()
						.OrderBy(g => g.GroupId)
						.Select(g => $"`{g.GroupId}` _{(string.IsNullOrEmpty(g.Name) ? "(no name)" : g.Name)}_ · limit {(g.RoleLimit == 0 ? "any" : g.RoleLimit.ToString())} · {publicRoles.Count(r => r.PublicRoleGroupId == g.GroupId)} roles")
						.ToList()));

					List<ReactionAssignedRole> reactionRoles;
					server.ReactionRolesLock.Wait();
					try
					{
						reactionRoles = server.ReactionAssignedRoles.ToList();
					}
					finally
					{
						server.ReactionRolesLock.Release();
					}
					sections.Add(("Reaction roles", reactionRoles.OrderBy(r => r.MessageId)
						.Select(r => $"message `{r.MessageId}` · {r.Emoji} → <@&{r.RoleId}>").ToList()));
					break;

				case "channels":
					sections.Add(("Ignored channels", server.IgnoredChannels.Select(id => $"<#{id}>").ToList()));
					sections.Add(("Auto-announced channels", server.AutoAnnounceChannels.Select(id => $"<#{id}>").ToList()));
					break;

				case "custom-commands":
					sections.Add(("Custom commands", server.CustomCommands.Values.OrderBy(c => c.CommandId)
						.Select(c => $"`{server.Config.CommandPrefix}{c.CommandId}`{(c.MentionsEnabled ? " (mentions)" : "")} · {Truncate(Regex.Replace(c.Description ?? "", "\\s+", " "), 60)}")
						.ToList()));
					break;

				case "profiles":
					if( !server.Config.ProfileEnabled )
						sections.Add(("Profiles are disabled", new List<string>{"Enable them with `/config social set setting:profile_enabled`."}));
					sections.Add(("Profile fields", dbContext.ProfileOptions.AsQueryable().Where(o => o.ServerId == server.Id).AsEnumerable()
						.OrderBy(o => o.Order).Select(FormatProfileOption).ToList()));
					break;
			}

			string title = $"/config {group}";
			List<Embed> embeds = new List<Embed>();
			StringBuilder description = new StringBuilder();
			foreach( (string section, List<string> lines) in sections )
			{
				List<string> sectionLines = new List<string>{$"**{section}**"};
				sectionLines.AddRange(lines.Count > 0 ? lines : new List<string>{"_none_"});
				sectionLines[^1] += "\n";
				foreach( string line in sectionLines )
				{
					if( description.Length + line.Length + 1 > 4000 )
					{
						embeds.Add(new EmbedBuilder().WithTitle(title).WithDescription(description.ToString()).Build());
						description.Clear();
					}
					description.AppendLine(line);
				}
			}
			if( description.Length > 0 )
				embeds.Add(new EmbedBuilder().WithTitle(title).WithDescription(description.ToString()).Build());
			return embeds;
		}

// Autocomplete

		private List<AutocompleteResult> GetConfigListAutocomplete(Server server, SocketAutocompleteInteraction interaction, string optionName, string input)
		{
			string subcommand = interaction.Data.Options.FirstOrDefault(o => o.Type == ApplicationCommandOptionType.SubCommand)?.Name;
			List<AutocompleteResult> results = new List<AutocompleteResult>();

			bool Matches(params string[] values) => string.IsNullOrEmpty(input) || values.Any(v => v != null && v.Contains(input, StringComparison.OrdinalIgnoreCase));

			switch( optionName )
			{
				case "group":
					using( ServerContext dbContext = ServerContext.Create(this.DbConnectionString) )
					{
						if( subcommand == "public-group" )
							results.Add(new AutocompleteResult("0 · no group", 0L));
						results.AddRange(dbContext.PublicRoleGroups.AsQueryable().Where(g => g.ServerId == server.Id).AsEnumerable()
							.Where(g => Matches(g.GroupId.ToString(), g.Name))
							.OrderBy(g => g.GroupId)
							.Select(g => new AutocompleteResult(Truncate($"{g.GroupId} · {(string.IsNullOrEmpty(g.Name) ? "(no name)" : g.Name)} · limit {(g.RoleLimit == 0 ? "any" : g.RoleLimit.ToString())}", 100), g.GroupId)));
					}
					break;

				case "command":
					if( subcommand == "set" && CustomCommandIdRegex.IsMatch(input) && !server.CustomCommands.ContainsKey(input.ToLower()) )
						results.Add(new AutocompleteResult($"{input} · create a new command", input));
					results.AddRange(server.CustomCommands.Values
						.Where(c => Matches(c.CommandId, c.Description))
						.OrderBy(c => c.CommandId.StartsWith(input, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(c => c.CommandId)
						.Select(c => new AutocompleteResult(Truncate($"{c.CommandId} · {Regex.Replace(c.Description ?? "", "\\s+", " ")}", 100), c.CommandId)));
					break;

				case "option":
					using( ServerContext dbContext = ServerContext.Create(this.DbConnectionString) )
					{
						List<ProfileOption> options = dbContext.ProfileOptions.AsQueryable().Where(o => o.ServerId == server.Id).ToList();
						if( subcommand == "set" && ProfileOptionNameRegex.IsMatch(input) && options.All(o => o.Option != input) )
							results.Add(new AutocompleteResult($"{input} · create a new field", input));
						results.AddRange(options
							.Where(o => Matches(o.Option, o.OptionAlt, o.Label))
							.OrderBy(o => o.Order)
							.Select(o => new AutocompleteResult(Truncate($"{o.Option} · {o.OptionAlt} · {o.Label}", 100), o.Option)));
					}
					break;
			}

			return results.Take(25).ToList();
		}
	}
}
