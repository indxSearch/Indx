namespace IndxServer.Services
{
#pragma warning disable 1591
    /// <summary>
    /// Result of resolving a team-scoped request: the owning team and the requesting user's
    /// role on it. <see cref="TeamId"/> (as a string) is the owner key used by the storage layer.
    /// </summary>
    public sealed record TeamContext(Guid TeamId, string TeamName, string Role)
    {
        /// <summary>The owner key the storage layer expects (where it used to receive a userId).</summary>
        public string OwnerKey => TeamId.ToString();
    }

    /// <summary>
    /// Resolves <c>{teamName}</c> + the JWT user id into a <see cref="TeamContext"/>, checking
    /// membership server-side on every request — so removing a user from a team takes effect
    /// immediately, without waiting for their JWT to expire. Returns null when the team is
    /// unknown or the user is not a member (caller maps that to 403).
    /// <para>Read through <see cref="TeamAccessCache"/> (27 Nov 2026), which every save that touches
    /// teams, members or users empties, so a removal still takes effect on the next request.</para>
    /// </summary>
    public class TeamContextResolver(TeamService teams, TeamAccessCache cache)
    {
        private TeamAccessCache.TeamEntry? Team(string teamName)
        {
            if (cache.TryGetTeam(teamName, out var held)) return held;
            long version = cache.Version;
            var team = teams.GetByName(teamName);
            if (team == null) return null;
            var entry = new TeamAccessCache.TeamEntry(team.Id, team.Name);
            cache.StoreTeam(teamName, entry, version);
            return entry;
        }

        private async Task<TeamAccessCache.TeamEntry?> TeamAsync(string teamName)
        {
            if (cache.TryGetTeam(teamName, out var held)) return held;
            long version = cache.Version;
            var team = await teams.GetByNameAsync(teamName);
            if (team == null) return null;
            var entry = new TeamAccessCache.TeamEntry(team.Id, team.Name);
            cache.StoreTeam(teamName, entry, version);
            return entry;
        }

        private string? Role(Guid teamId, string userId)
        {
            if (cache.TryGetRole(teamId, userId, out var held)) return held;
            long version = cache.Version;
            var role = teams.GetRole(teamId, userId);
            if (role != null) cache.StoreRole(teamId, userId, role, version);
            return role;
        }

        private async Task<string?> RoleAsync(Guid teamId, string userId)
        {
            if (cache.TryGetRole(teamId, userId, out var held)) return held;
            long version = cache.Version;
            var role = await teams.GetRoleAsync(teamId, userId);
            if (role != null) cache.StoreRole(teamId, userId, role, version);
            return role;
        }

        public async Task<TeamContext?> ResolveAsync(string teamName, string userId)
        {
            if (string.IsNullOrWhiteSpace(teamName) || string.IsNullOrWhiteSpace(userId))
                return null;

            var team = await TeamAsync(teamName);
            if (team == null)
                return null;

            var role = await RoleAsync(team.Id, userId);
            if (role == null)
                return null; // not a member

            return new TeamContext(team.Id, team.Name, role);
        }

        /// <summary>
        /// Synchronous resolve for the MVC request path (SQLite is a sync provider). A scoped API
        /// key resolves only its own team; any other gives the same null as a team the user is not
        /// in. The key's scope is a required argument on purpose — pass null only for a principal
        /// that has none (<see cref="ApiKeyScope.For"/> returns that).
        /// </summary>
        /// <para>
        /// A team key has no user, so <paramref name="userId"/> is ignored for it: it reaches its own
        /// team and acts with <see cref="ApiKeyScope.TeamKeyRole"/>.
        /// </para>
        public TeamContext? Resolve(string teamName, string? userId, ApiKeyScope? keyScope)
        {
            var teamKey = keyScope?.IsTeamKey == true;
            if (string.IsNullOrWhiteSpace(teamName) || (!teamKey && string.IsNullOrWhiteSpace(userId)))
                return null;

            var team = Team(teamName);
            if (team == null)
                return null;
            if (keyScope != null && !keyScope.AllowsTeam(team.Id))
                return null;
            if (teamKey)
                return new TeamContext(team.Id, team.Name, keyScope!.TeamKeyRole);

            var role = Role(team.Id, userId!);
            if (role == null)
                return null;

            return new TeamContext(team.Id, team.Name, role);
        }
    }
#pragma warning restore 1591
}
