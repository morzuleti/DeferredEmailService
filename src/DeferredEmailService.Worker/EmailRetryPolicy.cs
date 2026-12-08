using DeferredEmailService.Shared.Models;

namespace DeferredEmailService.Worker;

public record RetryDecision(
    string NextStatus,
    int NewAttemptCount,
    DateTime NextAvailableAt,
    bool IsExhausted);

public static class EmailRetryPolicy
{
    public static RetryDecision Decide(EmailMessage email, DateTime now, int? jitterSeconds = null)
    {
        var newAttempts = email.AttemptCount + 1;
        var exhausted = newAttempts >= EmailMessage.MaxAttempts;

        if (exhausted)
            return new RetryDecision("DeadLetter", newAttempts, now, true);

        var baseDelay = (int)Math.Pow(4, newAttempts) * 30;
        var jitter = jitterSeconds ?? Random.Shared.Next(0, 15);
        var delaySeconds = baseDelay + jitter;

        return new RetryDecision("Pending", newAttempts, now.AddSeconds(delaySeconds), false);
    }
}