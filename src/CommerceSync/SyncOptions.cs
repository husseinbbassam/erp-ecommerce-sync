using System.ComponentModel.DataAnnotations;

namespace CommerceSync;

/// <summary>Bound from the "Sync" configuration section, e.g. the environment variable Sync__Workers.</summary>
public class SyncOptions : IValidatableObject
{
    [Required] public string Database { get; set; } = "";
    [Required] public Uri? ErpUrl { get; set; }
    [Required] public Uri? ShopUrl { get; set; }

    /// <summary>How often the shop and the ERP are asked for changes.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a worker waits before looking again after it found nothing to send.</summary>
    public TimeSpan IdleDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Parallel senders. 0 turns sending off; imports still fill the outbox.</summary>
    [Range(0, 64)] public int Workers { get; set; } = 4;

    public TimeSpan HttpTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a claimed message belongs to one worker. After that, another worker may take it.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(30);

    [Range(1, 100)] public int MaxAttempts { get; set; } = 8;
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Wait between the two comparisons, so changes that are merely in transit are not reported.</summary>
    public TimeSpan ReconcileConfirmDelay { get; set; } = TimeSpan.FromSeconds(10);

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        // One attempt makes at most two calls (look up, then create). If the lease could end
        // while a call is still running, two workers could send the same message at once.
        if (Lease <= HttpTimeout * 2)
            yield return new ValidationResult("Lease must be longer than twice HttpTimeout.", [nameof(Lease)]);
    }
}
