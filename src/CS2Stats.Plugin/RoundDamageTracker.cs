namespace CS2Stats.Plugin;

// Damage dealt to enemies during the current round. player_hurt reports the raw damage of the hit, which can exceed the
// health the victim had left: only the health really removed counts.
public sealed class RoundDamageTracker
{
    private const int FullHealth = 100;

    private readonly Dictionary<ulong, int> _dealt = new();
    private readonly Dictionary<int, int> _healthBySlot = new();

    public void Reset()
    {
        _dealt.Clear();
        _healthBySlot.Clear();
    }

    // attacker: null when the damage must not be credited (world, bot, teammate, self).
    public void Hurt(ulong? attacker, int victimSlot, int damage, int healthLeft)
    {
        var before = _healthBySlot.GetValueOrDefault(victimSlot, Math.Max(FullHealth, healthLeft));
        _healthBySlot[victimSlot] = healthLeft;
        if (attacker is { } id)
            _dealt[id] = DealtBy(id) + Math.Clamp(damage, 0, Math.Max(0, before));
    }

    public int DealtBy(ulong steamId) => _dealt.GetValueOrDefault(steamId);
}
