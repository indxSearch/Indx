using IndxServer.Data;
using Microsoft.EntityFrameworkCore;

namespace IndxServer.Services
{
#pragma warning disable 1591
    /// <summary>
    /// Server-side team and membership management. Team CRUD is intentionally NOT exposed over
    /// HTTP — the Blazor pages (and registration) call this service directly. The team
    /// <see cref="Team.Name"/> is the only human-facing name; it is globally unique and URL-safe.
    /// </summary>
    public class TeamService(ApplicationDbContext db, IEditionService edition, ITeamDatasets engines,
        StatisticsService statistics, ILogger<TeamService> logger)
    {
        /// <summary>Thrown when an operation would violate a team invariant (name taken, last admin, etc.).</summary>
        public sealed class TeamException(string message) : Exception(message);

        // ---- Reads -------------------------------------------------------------------------

        public Task<Team?> GetByNameAsync(string name) =>
            db.Teams.FirstOrDefaultAsync(t => t.Name == name);

        public Task<Team?> GetByIdAsync(Guid teamId) =>
            db.Teams.FirstOrDefaultAsync(t => t.Id == teamId);

        // Synchronous variants for the request-path resolver. SQLite is a synchronous provider,
        // so these don't block a thread-pool thread on real I/O.
        public Team? GetByName(string name) =>
            db.Teams.FirstOrDefault(t => t.Name == name);

        public string? GetRole(Guid teamId, string userId) =>
            db.TeamMembers.FirstOrDefault(m => m.TeamId == teamId && m.UserId == userId)?.Role;

        /// <summary>
        /// The teams a request's caller can reach, with the role it acts with on each: the user's
        /// teams, or for a team key its one team (none if the team is gone). Not narrowed to a
        /// personal key's team; callers filter by <see cref="ApiKeyScope.AllowsTeam"/> as before.
        /// </summary>
        public async Task<List<(Team Team, string Role)>> GetTeamsForCallerAsync(string? userId, ApiKeyScope? keyScope)
        {
            if (keyScope?.IsTeamKey == true)
                return await GetByIdAsync(keyScope.TeamId) is { } team ? [(team, keyScope.TeamKeyRole)] : [];
            return string.IsNullOrEmpty(userId) ? [] : await GetTeamsForUserAsync(userId);
        }

        /// <summary>
        /// Names of the teams where <paramref name="userId"/> is the only Admin: deleting that user
        /// would leave each with nobody who can manage it. Static over a context so the minimal-API
        /// account endpoint and the admin page share one definition.
        /// </summary>
        public static Task<List<string>> TeamsOnlyAdministeredByAsync(ApplicationDbContext db, string userId) =>
            db.TeamMembers
                .Where(m => m.UserId == userId && m.Role == TeamRoles.Admin)
                .Where(m => !db.TeamMembers.Any(other =>
                    other.TeamId == m.TeamId && other.UserId != userId && other.Role == TeamRoles.Admin))
                .Join(db.Teams, m => m.TeamId, t => t.Id, (m, t) => t.Name)
                .OrderBy(n => n)
                .ToListAsync();

        /// <summary>All teams the user belongs to, with the user's role on each.</summary>
        public async Task<List<(Team Team, string Role)>> GetTeamsForUserAsync(string userId)
        {
            var rows = await db.TeamMembers
                .Where(m => m.UserId == userId)
                .Join(db.Teams, m => m.TeamId, t => t.Id, (m, t) => new { t, m.Role })
                .OrderBy(x => x.t.Name)
                .ToListAsync();
            return rows.Select(x => (x.t, x.Role)).ToList();
        }

        /// <summary>The team the user last opened, or null when never set. Membership is not
        /// checked here — <see cref="ActiveTeamState"/> does that against the live team list.</summary>
        public async Task<Guid?> GetLastTeamIdAsync(string userId) =>
            await db.Users.Where(u => u.Id == userId).Select(u => u.LastTeamId).FirstOrDefaultAsync();

        /// <summary>Remember the team the user just opened. No-op when unchanged.</summary>
        public async Task SetLastTeamAsync(string userId, Guid teamId)
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId);
            if (user == null || user.LastTeamId == teamId) return;
            user.LastTeamId = teamId;
            await db.SaveChangesAsync();
        }

        public async Task<string?> GetRoleAsync(Guid teamId, string userId) =>
            (await db.TeamMembers.FirstOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId))?.Role;

        public Task<List<TeamMember>> GetMembersAsync(Guid teamId) =>
            db.TeamMembers.Where(m => m.TeamId == teamId).ToListAsync();

        /// <summary>Every membership row across all teams, for the admin overview.</summary>
        public Task<List<TeamMember>> GetAllMembersAsync() =>
            db.TeamMembers.ToListAsync();

        /// <summary>All teams (admin view).</summary>
        public Task<List<Team>> GetAllAsync() =>
            db.Teams.OrderBy(t => t.Name).ToListAsync();

        /// <summary>All teams with their member counts, ordered by name (admin view).</summary>
        public async Task<List<(Team Team, int MemberCount)>> GetAllWithMemberCountsAsync()
        {
            var teams = await db.Teams.OrderBy(t => t.Name).ToListAsync();
            var counts = await db.TeamMembers
                .GroupBy(m => m.TeamId)
                .Select(g => new { TeamId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.TeamId, x => x.Count);
            return teams.Select(t => (t, counts.GetValueOrDefault(t.Id))).ToList();
        }

        // ---- Team CRUD ---------------------------------------------------------------------

        /// <summary>
        /// Creates a team with the given (raw) name — sanitised to a URL-safe, globally-unique
        /// slug — and makes <paramref name="ownerUserId"/> its first Admin. Both rows commit together.
        /// </summary>
        public async Task<Team> CreateTeamAsync(string rawName, string ownerUserId, bool enforcePlanLimit = true)
        {
            // Tier guardrail applies only to user-initiated team creation. Internal provisioning
            // (a new user's personal team via CreatePersonalTeamAsync) and the startup migration
            // pass enforcePlanLimit: false, so the app never blocks its own bootstrap — the Free
            // single-team limit is about *additional* teams a user tries to create.
            if (enforcePlanLimit
                && !edition.IsEnabled(EditionFeature.MultipleUsers)
                && await db.Teams.AnyAsync())
                throw new TeamException(
                    "Additional teams require the Professional plan. Upgrade to add more.");

            var name = await EnsureUniqueNameAsync(TeamSlug.Sanitize(rawName));
            var team = new Team { Id = Guid.NewGuid(), Name = name, CreatedAt = DateTime.UtcNow };
            db.Teams.Add(team);
            db.TeamMembers.Add(new TeamMember
            {
                TeamId = team.Id, UserId = ownerUserId, Role = TeamRoles.Admin, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return team;
        }

        /// <summary>
        /// Creates the personal team for a freshly-registered user. Name comes from the optional
        /// form field, else the email prefix; always sanitised and made unique.
        /// </summary>
        public Task<Team> CreatePersonalTeamAsync(ApplicationUser user, string? requestedName)
        {
            var basis = !string.IsNullOrWhiteSpace(requestedName)
                ? requestedName
                : (user.Email ?? user.UserName ?? "team").Split('@')[0];
            // Personal team is part of provisioning, not a user-initiated "create another team",
            // so it is exempt from the plan limit (every user gets their own team).
            return CreateTeamAsync(basis, user.Id, enforcePlanLimit: false);
        }

        /// <summary>Renames a team. Surrogate Id is the key, so no references need rewriting.</summary>
        public async Task RenameTeamAsync(Guid teamId, string newRawName)
        {
            var team = await db.Teams.FirstOrDefaultAsync(t => t.Id == teamId)
                       ?? throw new TeamException("Team not found.");
            var newName = TeamSlug.Sanitize(newRawName);
            if (newName != team.Name)
                team.Name = await EnsureUniqueNameAsync(newName);
            await db.SaveChangesAsync();
        }

        /// <summary>Deletes a team. Membership rows cascade; dataset reassignment is the caller's concern.</summary>
        /// <summary>Names of the datasets the team owns (the engine registry keys them by team id).</summary>
        public List<string> GetDatasetNames(Guid teamId)
        {
            try { return engines.GetTeamDataSets(teamId.ToString()); }
            catch (Exception ex)
            {
                // An empty list keeps the page up; the log says it was a failure, not an empty team.
                logger.LogError(ex, "Listing the datasets of team {TeamId} failed", teamId);
                return [];
            }
        }

        /// <summary>
        /// Deletes the team and everything it owns. Datasets go first, through the registry's
        /// DeleteDataSet so engines are disposed and rows, synonyms, boost rules and metadata are
        /// removed together — the team row alone lives in identity.db, and removing only that
        /// used to leave every dataset orphaned in indx.db, unreachable but still holding disk and
        /// memory. Returns how many datasets were deleted.
        /// </summary>
        public async Task<int> DeleteTeamAsync(Guid teamId)
        {
            var team = await db.Teams.FirstOrDefaultAsync(t => t.Id == teamId);
            if (team == null) return 0;

            var owner = team.Id.ToString();
            var names = GetDatasetNames(team.Id);
            // Off the caller's thread: disposing a loaded engine can take seconds.
            // One already being deleted or moved (DatasetOperation) is refused here; it stays in the
            // list below until that is done, and the team is kept, saying which.
            var deleted = await Task.Run(() => names.Count(name =>
            {
                try { return engines.DeleteDataSet(name, owner); }
                catch (InvalidOperationException) { return false; }
            }));
            var left = GetDatasetNames(team.Id);
            if (left.Count > 0)
                throw new TeamException($"Could not delete {left.Count} dataset(s) of the team ({string.Join(", ", left)}); the team was kept.");

            // Statistics are keyed on the customer's names and survive dataset deletion, but a
            // deleted TEAM id is ours and nothing can resume it - so the team's rows go with it.
            if (statistics.Enabled)
            {
                // Flushed first: the datasets' delete events are still queued, and written after
                // the purge they would be left under a team that is gone.
                statistics.Writer?.Flush();
                statistics.Store!.PurgeTeam(owner);
            }

            db.Invites.RemoveRange(db.Invites.Where(i => i.TeamId == team.Id));
            // The keys that reach this team, its own and its members' personal ones: a key is bound to
            // the team's id, which is gone with it, so they reach nothing, not even a new team of the
            // same name. Left behind (until 16 Nov 2026) they stayed in their owners' lists and were
            // warned about as they expired.
            db.ApiKeys.RemoveRange(db.ApiKeys.Where(k => k.TeamId == team.Id));
            db.Teams.Remove(team);
            await db.SaveChangesAsync();
            return deleted;
        }

        // ---- Membership --------------------------------------------------------------------

        public async Task AddMemberAsync(Guid teamId, string userId, string role)
        {
            if (!TeamRoles.IsValid(role))
                throw new TeamException($"Invalid role '{role}'.");

            var existing = await db.TeamMembers.FirstOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId);
            if (existing != null)
            {
                existing.Role = role; // idempotent add doubles as role change — no limit check
            }
            else
            {
                // Tier guardrail: without MultipleUsers (Free plan) a team is the owner only, so
                // adding any further member is blocked. The owner is added directly in
                // CreateTeamAsync, never here, so this gate only ever rejects additional members.
                if (!edition.IsEnabled(EditionFeature.MultipleUsers))
                    throw new TeamException(
                        "Adding team members requires the Professional plan. Upgrade to collaborate.");

                db.TeamMembers.Add(new TeamMember
                {
                    TeamId = teamId, UserId = userId, Role = role, CreatedAt = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync();
        }

        public async Task ChangeRoleAsync(Guid teamId, string userId, string role)
        {
            if (!TeamRoles.IsValid(role))
                throw new TeamException($"Invalid role '{role}'.");

            var member = await db.TeamMembers.FirstOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId)
                         ?? throw new TeamException("User is not a member of this team.");

            if (member.Role == TeamRoles.Admin && role != TeamRoles.Admin && await IsLastAdminAsync(teamId, userId))
                throw new TeamException("Cannot demote the last Admin of the team.");

            member.Role = role;
            await db.SaveChangesAsync();
        }

        public async Task RemoveMemberAsync(Guid teamId, string userId)
        {
            var member = await db.TeamMembers.FirstOrDefaultAsync(m => m.TeamId == teamId && m.UserId == userId);
            if (member == null) return;

            if (member.Role == TeamRoles.Admin && await IsLastAdminAsync(teamId, userId))
                throw new TeamException("Cannot remove the last Admin of the team.");

            db.TeamMembers.Remove(member);
            await db.SaveChangesAsync();
        }

        // ---- Helpers -----------------------------------------------------------------------

        /// <summary>
        /// Throws <see cref="TeamException"/> unless <paramref name="actingUserId"/> is an Admin of
        /// the team now, as the database has it. The console keeps the role it read when its page
        /// opened, and its own context may hold the membership as it was then, so what a page shows
        /// is not what is asked here: the row is read fresh and untracked. Called before every
        /// change a team's settings page makes to the team or to another member.
        /// </summary>
        public async Task RequireAdminAsync(Guid teamId, string actingUserId)
        {
            var role = await db.TeamMembers.AsNoTracking()
                .Where(m => m.TeamId == teamId && m.UserId == actingUserId)
                .Select(m => m.Role).FirstOrDefaultAsync();
            if (!TeamRoles.CanAdmin(role))
                throw new TeamException(role == null
                    ? "You are no longer a member of this team. Reload the page."
                    : "Only an Admin of the team can do this, and your role has changed. Reload the page.");
        }

        /// <summary>True if <paramref name="userId"/> is the only Admin left on the team.</summary>
        public async Task<bool> IsLastAdminAsync(Guid teamId, string userId)
        {
            var otherAdmins = await db.TeamMembers
                .CountAsync(m => m.TeamId == teamId && m.Role == TeamRoles.Admin && m.UserId != userId);
            return otherAdmins == 0;
        }

        /// <summary>
        /// Returns <paramref name="baseName"/> if free, else appends -2, -3, … until unique.
        /// The unique index on Team.Name is the final guard against races.
        /// </summary>
        private async Task<string> EnsureUniqueNameAsync(string baseName)
        {
            if (!await db.Teams.AnyAsync(t => t.Name == baseName))
                return baseName;

            for (var i = 2; ; i++)
            {
                var suffix = "-" + i;
                var candidate = baseName.Length + suffix.Length > TeamSlug.MaxLength
                    ? baseName[..(TeamSlug.MaxLength - suffix.Length)] + suffix
                    : baseName + suffix;
                if (!await db.Teams.AnyAsync(t => t.Name == candidate))
                    return candidate;
            }
        }
    }
#pragma warning restore 1591
}
