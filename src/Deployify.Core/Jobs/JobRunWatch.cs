using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Interfaces;

namespace Deployify.Core.Jobs;

/// <summary>
/// What a target knows of a run-once job it has started, from one look to the next. The job runs on
/// whether or not the platform can be asked about it, so a look that fails is no reason to give up on
/// it: the target looks again, until the run's time is up.
/// </summary>
/// <param name="request">The run that was asked for.</param>
/// <param name="lostAfter">
/// How many times in a row the platform must say it doesn't know the run before it counts as gone. More
/// than one for a platform that may not list a run right after it was started.
/// </param>
public sealed class JobRunWatch(JobRunRequest request, int lostAfter = 1)
{
    /// <summary>For a cloud platform, whose API can be behind on what was just started (as ECS documents).</summary>
    public const int CloudLostAfter = 10;

    private string? _unanswered;
    private int _unknown;

    /// <summary>The platform no longer knows the run.</summary>
    public bool Lost => _unknown >= lostAfter;

    /// <summary>
    /// The run's status from <paramref name="read"/>, which returns null when the platform doesn't know the
    /// run. Null when it doesn't, and when it couldn't be asked, which is reported once until it answers again.
    /// </summary>
    public async Task<T?> LookAsync<T>(Func<Task<T?>> read, CancellationToken ct) where T : class
    {
        T? status;
        try
        {
            status = await read();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // a request that timed out can be an OperationCanceledException
        {
            if (_unanswered is null)
            {
                request.OnProgress?.Invoke($"could not read the run's state, trying again: {ex.Message}");
            }

            _unanswered = ex.Message;
            return null;
        }

        _unanswered = null;
        _unknown = status is null ? _unknown + 1 : 0;
        return status;
    }

    /// <summary>
    /// Stops a run that is lost or out of time, so it doesn't change anything after the apply gave up on
    /// it, and returns why the run failed: <paramref name="lost"/> or <paramref name="running"/> ("still
    /// running"), or that its state is unknown; and whether it was stopped.
    /// </summary>
    public async Task<string> GiveUpAsync(string lost, string running, Func<Task> stop)
    {
        string? stopError = null;
        try
        {
            await stop();
        }
        catch (Exception ex)
        {
            stopError = ex.Message;
        }

        if (Lost)
        {
            return lost;
        }

        var time = $"{request.Timeout.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture)} min";
        var why = _unanswered is null && _unknown == 0
            ? $"{running} after {time}"
            : $"the run's state could not be read when its {time} were up, so how it ended is unknown ({_unanswered ?? "it wasn't found"})";
        return stopError is null ? $"{why}; it was stopped" : $"{why}; it could not be stopped and may still run ({stopError})";
    }
}
