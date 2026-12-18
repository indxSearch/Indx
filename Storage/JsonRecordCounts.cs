using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace IndxServer.Storage;

/// <summary>
/// How many records each dataset holds in a database file's JsonData, counted once and then kept
/// by the writes (27 Nov 2026). <c>COUNT(*)</c> walks every index entry of the dataset, 15 ms at
/// 100 000 records, and GET status asked it on every call, the route clients poll while a dataset
/// builds.
///
/// <para>Every write that changes how many rows a dataset holds commits through
/// <see cref="Commit"/>, which applies its change in the same lock as the commit, and a count is
/// taken and stored in that lock too. So a count either sees a write and stores the result, or
/// misses it and has it applied after: never both. A write made on a connection the caller owns
/// (the public <see cref="SqLiteManager"/> overloads that take one) is outside it: its commit is
/// not seen, so the dataset is marked uncounted for the life of the process and asked of the
/// database each time, as before.</para>
///
/// <para>One per database file, by its full path, so two servers in a test process do not share
/// one. A file replaced under a running process (a restore) is replaced with the process stopped.</para>
/// </summary>
internal sealed class JsonRecordCounts
{
    private static readonly ConcurrentDictionary<string, JsonRecordCounts> ByFile = new(StringComparer.OrdinalIgnoreCase);

    internal static JsonRecordCounts For(string databaseFileFullPath) =>
        ByFile.GetOrAdd(Path.GetFullPath(databaseFileFullPath), _ => new JsonRecordCounts());

    private readonly object _gate = new();
    private readonly Dictionary<(string Name, string User), int> _counts = new();
    private readonly HashSet<(string Name, string User)> _uncounted = new();

    /// <summary>The dataset's count, from what is held, or by <paramref name="count"/>, stored.</summary>
    internal int Get(string name, string user, Func<int> count)
    {
        lock (_gate)
        {
            if (_counts.TryGetValue((name, user), out int held))
                return held;
            int counted = count();
            if (!_uncounted.Contains((name, user)))
                _counts[(name, user)] = counted;
            return counted;
        }
    }

    /// <summary>Commits and, in the same lock, applies what the commit did to the count.</summary>
    internal void Commit(Action commit, Action<Change> applied)
    {
        lock (_gate)
        {
            commit();
            applied(new Change(this));
        }
    }

    /// <summary>A dataset written on a connection whose commit is not seen here: never held again.</summary>
    internal void MarkUncounted(string name, string user)
    {
        lock (_gate)
        {
            _uncounted.Add((name, user));
            _counts.Remove((name, user));
        }
    }

    /// <summary>The changes a commit can make, applied under the lock. A count not held stays not
    /// held: it is taken when next asked.</summary>
    internal readonly struct Change
    {
        private readonly JsonRecordCounts _owner;
        internal Change(JsonRecordCounts owner) => _owner = owner;

        internal void Add(string name, string user, int delta)
        {
            if (delta != 0 && _owner._counts.TryGetValue((name, user), out int held))
                _owner._counts[(name, user)] = Math.Max(0, held + delta);
        }

        internal void Set(string name, string user, int count)
        {
            if (!_owner._uncounted.Contains((name, user)))
                _owner._counts[(name, user)] = count;
        }

        internal void Forget(string name, string user) => _owner._counts.Remove((name, user));

        internal void ForgetUser(string user)
        {
            foreach (var key in _owner._counts.Keys.Where(k => k.User == user).ToList())
                _owner._counts.Remove(key);
        }

        internal void ForgetAll() => _owner._counts.Clear();

        internal void Move(string fromName, string fromUser, string toName, string toUser)
        {
            bool had = _owner._counts.Remove((fromName, fromUser), out int held);
            _owner._counts.Remove((toName, toUser));
            bool uncounted = _owner._uncounted.Remove((fromName, fromUser));
            if (uncounted) _owner._uncounted.Add((toName, toUser));
            else if (had) _owner._counts[(toName, toUser)] = held;
        }
    }
}
