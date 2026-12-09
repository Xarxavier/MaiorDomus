using Microsoft.Extensions.Logging;

namespace Maiordomus.Infrastructure.Telegram;

/// <summary>
/// What every sender of the bot knows about Telegram right now, shared across the process (a singleton):
/// <list type="bullet">
/// <item>Flood control: any 429 blocks drafts, typing, notices and replies until its <c>retry_after</c> has passed
/// (<see cref="Block"/>, <see cref="Remaining"/>), at most <see cref="MaxBlock"/>; senders wait or skip instead of hitting
/// it again. Measured on the monotonic clock (<see cref="TimeProvider.GetTimestamp"/>), so a wall-clock step back never
/// stretches it. Logged once when it starts holding and once when it lets requests through again.</item>
/// <item>Reachability: the first failure to reach Telegram logs one Warning, the first success after that one Info, so
/// an outage is visible in the log without a line per chat and refresh.</item>
/// </list>
/// </summary>
public sealed class TelegramHealth(TimeProvider time, ILogger<TelegramHealth> logger)
{
    /// <summary>The longest flood-control hold honored; a larger <c>retry_after</c> is capped, so one answer never stalls the bot.</summary>
    public static readonly TimeSpan MaxBlock = TimeSpan.FromSeconds(60);

    private readonly Lock _gate = new();
    private long _blockedUntil = long.MinValue;
    private bool _blocked;
    private bool _unreachable;

    /// <summary>Telegram asked to wait <paramref name="retryAfter"/> (capped to <see cref="MaxBlock"/>); a later end never moves back.</summary>
    public void Block(TimeSpan retryAfter)
    {
        var wait = retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter > MaxBlock ? MaxBlock : retryAfter;
        var until = time.GetTimestamp() + (long)(wait.TotalSeconds * time.TimestampFrequency);
        bool opened;
        lock (_gate)
        {
            if (until > _blockedUntil)
            {
                _blockedUntil = until;
            }

            opened = !_blocked && wait > TimeSpan.Zero;
            _blocked |= opened;
        }

        if (opened)
        {
            logger.LogWarning("Telegram flood control: holding every request for {Wait}.", wait);
        }
    }

    /// <summary>How long flood control still holds every request; zero when they may be sent now. Never more than <see cref="MaxBlock"/>.</summary>
    public TimeSpan Remaining
    {
        get
        {
            TimeSpan left;
            bool closed;
            lock (_gate)
            {
                var now = time.GetTimestamp();
                left = _blockedUntil > now ? TimeSpan.FromSeconds((double)(_blockedUntil - now) / time.TimestampFrequency) : TimeSpan.Zero;
                if (left > MaxBlock)
                {
                    // Only a misbehaving clock gets here: never hold longer than the cap.
                    _blockedUntil = now + (long)(MaxBlock.TotalSeconds * time.TimestampFrequency);
                    left = MaxBlock;
                }

                closed = _blocked && left == TimeSpan.Zero;
                _blocked &= !closed;
            }

            if (closed)
            {
                logger.LogInformation("Telegram flood control is over; requests go out again.");
            }

            return left;
        }
    }

    /// <summary>A request did not reach Telegram (network, timeout, 5xx); logged once when the outage starts.</summary>
    public void Unreachable(Exception ex)
    {
        lock (_gate)
        {
            if (_unreachable)
            {
                return;
            }

            _unreachable = true;
        }

        logger.LogWarning("Telegram is unreachable ({Error}); retrying as messages come.", ex.GetType().Name);
    }

    /// <summary>A request got an answer from Telegram; logged once when an outage ends.</summary>
    public void Reachable()
    {
        lock (_gate)
        {
            if (!_unreachable)
            {
                return;
            }

            _unreachable = false;
        }

        logger.LogInformation("Telegram is reachable again.");
    }
}
