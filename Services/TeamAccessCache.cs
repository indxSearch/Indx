using System.Collections.Concurrent;
using System.Diagnostics;

namespace IndxServer.Services
{
    /// <summary>
    /// The teams by name and the members' roles, as <see cref="TeamContextResolver"/> reads them on
    /// every team-scoped request (27 Nov 2026). Until then each request made two EF Core queries
    /// against identity.db, 0.13 ms of a search whose engine time is 0.04 ms on the six-core VM.
    ///
    /// <para>Removing a member still takes effect at once: <see cref="Data.ApplicationDbContext"/>
    /// empties the cache on every save that adds, changes or removes a team, a membership or a user,
    /// whichever code made it (TeamService, an invite, an account deleted through Identity). A read
    /// that raced a save is not kept: an entry is stored only if no save came between the read's
    /// start and its store (<see cref="Version"/>). <see cref="MaxAge"/> bounds what a write outside
    /// EF Core (none exists) could leave. Only what was found is kept: a name no team has, or a user
    /// who is no member, is asked of the database each time, so a caller cannot fill the cache.</para>
    ///
    /// <para>One per server (a singleton), so two servers in one test process never share one.</para>
    /// </summary>
    public sealed class TeamAccessCache
    {
        /// <summary>The longest an entry is used without asking the database again.</summary>
        public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

        /// <summary>A team as the resolver needs it: never the EF entity, which belongs to a context.</summary>
        public sealed record TeamEntry(Guid Id, string Name);

        private readonly ConcurrentDictionary<string, (TeamEntry Team, long At)> _teams = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(Guid Team, string User), (string Role, long At)> _roles = new();
        private long _version;

        /// <summary>Moves on with every save that could change what is held; read before a database
        /// read and passed to the store, which keeps nothing if it moved in between.</summary>
        public long Version => Interlocked.Read(ref _version);

        /// <summary>Everything held is let go of. Called after a save that touched teams, members or users.</summary>
        public void Invalidate()
        {
            Interlocked.Increment(ref _version);
            _teams.Clear();
            _roles.Clear();
        }

        public bool TryGetTeam(string name, out TeamEntry team)
        {
            if (_teams.TryGetValue(name, out var e) && Fresh(e.At)) { team = e.Team; return true; }
            team = null!;
            return false;
        }

        public void StoreTeam(string name, TeamEntry team, long versionBeforeRead)
        {
            _teams[name] = (team, Stopwatch.GetTimestamp());
            if (Version != versionBeforeRead) _teams.TryRemove(name, out _);
        }

        public bool TryGetRole(Guid teamId, string userId, out string role)
        {
            if (_roles.TryGetValue((teamId, userId), out var e) && Fresh(e.At)) { role = e.Role; return true; }
            role = null!;
            return false;
        }

        public void StoreRole(Guid teamId, string userId, string role, long versionBeforeRead)
        {
            _roles[(teamId, userId)] = (role, Stopwatch.GetTimestamp());
            if (Version != versionBeforeRead) _roles.TryRemove((teamId, userId), out _);
        }

        private static bool Fresh(long at) => Stopwatch.GetElapsedTime(at) < MaxAge;
    }
}
