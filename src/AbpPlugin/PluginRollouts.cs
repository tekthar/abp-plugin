using AbpPlugin.Packaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Volo.Abp.DependencyInjection;
using Volo.Abp.Domain.Entities;

namespace AbpPlugin.Hosting;

/// <summary>
/// A server running the host, as the others see it: its reconciler writes <see cref="SeenAt"/> every round, so an
/// upgrade knows which servers must load the new version before any of them switches. A server stopping removes its row;
/// one that stops answering drops out once it's gone quiet for three rounds.
/// </summary>
public class PluginServer : Entity<Guid>
{
    protected PluginServer()
    {
    }

    public PluginServer(Guid id, string name, DateTime startedAt)
        : base(id)
    {
        Name = name;
        StartedAt = SeenAt = startedAt;
    }

    public string Name { get; set; } = null!;

    public DateTime StartedAt { get; set; }

    public DateTime SeenAt { get; set; }
}

/// <summary>Where a rollout is: every server trying the version, then switching to it; then how it ended.</summary>
public static class PluginRolloutStages
{
    /// <summary>Every server loads the version and lets it go again, without running it: whether it can.</summary>
    public const string Trying = "trying";

    /// <summary>The table names the version: every server that runs the plugin switches to it.</summary>
    public const string Switching = "switching";

    public const string Done = "done";

    /// <summary>A server couldn't load it while trying, or it didn't migrate: no server switched.</summary>
    public const string Refused = "refused";

    /// <summary>A server couldn't switch to it: every server went back to the version before.</summary>
    public const string WentBack = "went-back";

    public static bool IsOpen(string stage) => stage is Trying or Switching;
}

/// <summary>
/// One plugin moving every server from one version to another (an upgrade, or going back), started by one server
/// under the site's rollout lock: the others answer each stage (<see cref="PluginRolloutAnswer"/>), and the server
/// that started it decides. Kept afterwards as the plugin's history of versions taken and refused.
/// </summary>
public class PluginRollout : Entity<Guid>
{
    protected PluginRollout()
    {
    }

    public PluginRollout(Guid id, string pluginKey, string fromVersion, string version, string? packageHash, string? packageBlob, bool goingBack, Guid startedBy)
        : base(id)
    {
        PluginKey = pluginKey;
        FromVersion = fromVersion;
        Version = version;
        PackageHash = packageHash;
        PackageBlob = packageBlob;
        GoingBack = goingBack;
        StartedBy = startedBy;
        StartedAt = DateTime.UtcNow;
        Stage = PluginRolloutStages.Trying;
    }

    public string PluginKey { get; private set; } = null!;

    public string FromVersion { get; private set; } = null!;

    public string Version { get; private set; } = null!;

    /// <summary>The version's package, which every server fetches and checks against this hash.</summary>
    public string? PackageHash { get; private set; }

    public string? PackageBlob { get; private set; }

    /// <summary>True when an admin is going back to the previous version.</summary>
    public bool GoingBack { get; private set; }

    /// <summary>The server that started it (<see cref="PluginServer"/>), which doesn't answer its own.</summary>
    public Guid StartedBy { get; private set; }

    public string Stage { get; set; } = null!;

    public DateTime StartedAt { get; private set; }

    public DateTime? EndedAt { get; set; }

    /// <summary>Why it was refused or went back: the server and what it said.</summary>
    public string? Error { get; set; }

    public void End(string stage, string? error = null)
    {
        Stage = stage;
        Error = error is null || error.Length <= 2000 ? error : error[..1999] + "…";
        EndedAt = DateTime.UtcNow;
    }
}

/// <summary>A server's answer to one stage of a rollout: done, or the error that stopped it.</summary>
public class PluginRolloutAnswer
{
    protected PluginRolloutAnswer()
    {
    }

    public PluginRolloutAnswer(Guid rolloutId, Guid serverId, string serverName, string stage, string? error)
    {
        RolloutId = rolloutId;
        ServerId = serverId;
        ServerName = serverName;
        Stage = stage;
        Error = error is null || error.Length <= 2000 ? error : error[..1999] + "…";
        At = DateTime.UtcNow;
    }

    public Guid RolloutId { get; private set; }

    public Guid ServerId { get; private set; }

    /// <summary>The server's name as it answered, for people, after it's gone.</summary>
    public string ServerName { get; private set; } = null!;

    public string Stage { get; private set; } = null!;

    /// <summary>Null when the server did it.</summary>
    public string? Error { get; private set; }

    public DateTime At { get; private set; }
}

/// <summary>
/// A version that wasn't taken or didn't stay: refused before any server switched (a server couldn't load it, or it
/// didn't migrate), or taken and gone back from (a server couldn't switch to it). The plugin stays on, or is back on, the
/// version before; <see cref="PluginInstallation.HeldVersion"/> names this one.
/// </summary>
public sealed class PluginRolloutException(string message, bool wentBack) : PluginException(message)
{
    /// <summary>True when servers had switched to it and went back; false when none switched.</summary>
    public bool WentBack { get; } = wentBack;
}

/// <summary>
/// Going back refused because the installed version migrated the plugin's tables as it came in: going back leaves them
/// as they are, which the previous version may not run on. Going back anyway is the admin's call
/// (<c>evenIfMigrated</c>), on its publisher's word.
/// </summary>
public sealed class PluginMigratedException(string message) : PluginException(message);

/// <summary>
/// This server, as the others know it: an ID for the life of the process and a name for people
/// (<c>PluginHost:ServerName</c>, else the machine's name).
/// </summary>
public sealed class PluginServerIdentity(IConfiguration configuration) : ISingletonDependency
{
    public Guid Id { get; } = Guid.NewGuid();

    public string Name { get; } = configuration["PluginHost:ServerName"] is { Length: > 0 } name ? name : Environment.MachineName;

    public DateTime StartedAt { get; } = DateTime.UtcNow;
}

/// <summary>
/// The servers' rows and the rollouts' records (<see cref="PluginServer"/>, <see cref="PluginRollout"/>,
/// <see cref="PluginRolloutAnswer"/>), each read or write in a scope of its own, outside any request's transaction.
/// </summary>
public sealed class PluginRolloutStore(IServiceScopeFactory scopes, PluginServerIdentity self, IConfiguration configuration) : ISingletonDependency
{
    /// <summary>How long a server may go without a round before it no longer counts: three rounds, and at least 45 seconds.</summary>
    public TimeSpan Quiet => TimeSpan.FromSeconds(Math.Max(45, 3 * Math.Max(5, configuration.GetValue("PluginHost:ReconcileSeconds", 15))));

    /// <summary>How long the server starting a rollout waits for the others' answers to a stage: <c>PluginHost:RolloutSeconds</c> (120).</summary>
    public TimeSpan Patience => TimeSpan.FromSeconds(Math.Max(10, configuration.GetValue("PluginHost:RolloutSeconds", 120)));

    /// <summary>Writes this server's row, seen now; and forgets servers quiet for a day, and rollouts ended a year ago.</summary>
    public async Task BeatAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        int seen = await db.PluginServers.Where(s => s.Id == self.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SeenAt, x => DateTime.UtcNow).SetProperty(x => x.Name, self.Name), cancellationToken);
        if (seen == 0)
        {
            db.PluginServers.Add(new PluginServer(self.Id, self.Name, self.StartedAt));
            await db.SaveChangesAsync(cancellationToken);
            await db.PluginServers.Where(s => s.Id == self.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.SeenAt, x => DateTime.UtcNow), cancellationToken);
        }

        await db.PluginServers.Where(s => s.SeenAt < DateTime.UtcNow.AddDays(-1)).ExecuteDeleteAsync(cancellationToken);
        // A rollout whose server stopped before it ended (the table is whatever that server last wrote).
        await db.PluginRollouts.Where(r => r.EndedAt == null && r.StartedAt < DateTime.UtcNow.AddDays(-1))
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.Stage, PluginRolloutStages.Refused)
                .SetProperty(x => x.Error, "Its server stopped before it ended.").SetProperty(x => x.EndedAt, x => DateTime.UtcNow), cancellationToken);
        await db.PluginRolloutAnswers.Where(a => db.PluginRollouts.Any(r => r.Id == a.RolloutId && r.EndedAt < DateTime.UtcNow.AddYears(-1)))
            .ExecuteDeleteAsync(cancellationToken);
        await db.PluginRollouts.Where(r => r.EndedAt < DateTime.UtcNow.AddYears(-1)).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Removes this server's row, as it stops: no rollout waits for it.</summary>
    public async Task LeaveAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        await db.PluginServers.Where(s => s.Id == self.Id).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>The other servers seen lately, by the database's clock.</summary>
    public async Task<List<PluginServer>> OthersAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        double quiet = Quiet.TotalSeconds;
        return await db.PluginServers.AsNoTracking().Where(s => s.Id != self.Id && s.SeenAt >= DateTime.UtcNow.AddSeconds(-quiet)).ToListAsync(cancellationToken);
    }

    public async Task SaveAsync(PluginRollout rollout, bool isNew, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        if (isNew)
        {
            db.PluginRollouts.Add(rollout);
        }
        else
        {
            db.PluginRollouts.Update(rollout);
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>This server's answer to a stage; a second answer to the same stage is dropped.</summary>
    public async Task AnswerAsync(Guid rolloutId, string stage, string? error, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        if (await db.PluginRolloutAnswers.AnyAsync(a => a.RolloutId == rolloutId && a.ServerId == self.Id && a.Stage == stage, cancellationToken))
        {
            return;
        }

        db.PluginRolloutAnswers.Add(new PluginRolloutAnswer(rolloutId, self.Id, self.Name, stage, error));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Answered meanwhile, by this server's other round.
        }
    }

    public async Task<List<PluginRolloutAnswer>> AnswersAsync(Guid rolloutId, string stage, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        return await db.PluginRolloutAnswers.AsNoTracking().Where(a => a.RolloutId == rolloutId && a.Stage == stage).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The rollouts another server started that wait for this one's answer to their stage, and those that ended in the
    /// last few minutes (a server that switched brings itself back at once rather than at its next round).
    /// </summary>
    public async Task<(List<PluginRollout> Open, List<PluginRollout> Ended)> ForThisServerAsync(CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        DateTime started = DateTime.UtcNow.AddHours(-1);
        DateTime ended = DateTime.UtcNow.AddMinutes(-5);
        List<PluginRollout> rollouts = await db.PluginRollouts.AsNoTracking()
            .Where(r => r.StartedBy != self.Id && ((r.EndedAt == null && r.StartedAt >= started) || r.EndedAt >= ended))
            .OrderBy(r => r.StartedAt).ToListAsync(cancellationToken);
        List<Guid> ids = rollouts.Select(r => r.Id).ToList();
        HashSet<(Guid, string)> answered = (await db.PluginRolloutAnswers.AsNoTracking()
            .Where(a => a.ServerId == self.Id && ids.Contains(a.RolloutId)).Select(a => new { a.RolloutId, a.Stage }).ToListAsync(cancellationToken))
            .Select(a => (a.RolloutId, a.Stage)).ToHashSet();
        return (rollouts.Where(r => r.EndedAt is null && PluginRolloutStages.IsOpen(r.Stage) && !answered.Contains((r.Id, r.Stage))).ToList(),
            rollouts.Where(r => r.EndedAt is not null).ToList());
    }

    /// <summary>A plugin's rollouts, newest first: the versions it took, refused and went back from.</summary>
    public async Task<List<PluginRollout>> HistoryAsync(string key, int take, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        IPluginsDbContext db = scope.ServiceProvider.GetRequiredService<IPluginsDbContext>();
        return await db.PluginRollouts.AsNoTracking().Where(r => r.PluginKey == key).OrderByDescending(r => r.StartedAt).Take(take).ToListAsync(cancellationToken);
    }
}
