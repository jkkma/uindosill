namespace Parakeet.Audio.Integrity;

internal enum UnitState
{
    Sound,

    /// <summary>Nothing but zeros where an encoder always writes something.</summary>
    Blank,

    /// <summary>Breaks a rule the format's encoders follow.</summary>
    Broken,
}

/// <summary>Turns a verdict on every encoded unit into the stretches that are damaged.</summary>
/// <remarks>
/// A blank unit is damage on its own. A broken one is only evidence: overwritten bytes pass the
/// check now and then by chance, and an encoder may not follow the rule at all. So broken units
/// count when they come together, and only in a file that has shown a long unbroken run of units
/// that do follow it, which an encoder that does not keep to the rule cannot produce by luck.
/// </remarks>
internal sealed class DamageRuns
{
    private const int LongestBridge = 8;
    private const int FewestBroken = 4;
    private const int TrustedRun = 256;

    private readonly List<Run> _runs = [];
    private Run _current;
    private int _soundRun;
    private bool _ruleHolds;

    public void Add(TimeSpan start, TimeSpan length, UnitState state)
    {
        if (state == UnitState.Sound)
        {
            _soundRun++;
            _ruleHolds |= _soundRun >= TrustedRun;
            if (_soundRun > LongestBridge)
            {
                Close();
            }

            return;
        }

        if (_current.Bad == 0)
        {
            _current = new Run { Start = start };
        }
        else
        {
            _current.Bridged += _soundRun;
        }

        _soundRun = 0;
        _current.End = start + length;
        if (state == UnitState.Blank)
        {
            if (_current.Blank++ == 0)
            {
                _current.BlankStart = start;
            }

            _current.BlankLength += length;
        }
        else
        {
            _current.Broken++;
        }
    }

    public List<DamagedSpan> Finish()
    {
        Close();
        var spans = new List<DamagedSpan>();
        foreach (var run in _runs)
        {
            if (_ruleHolds && run.Broken >= FewestBroken && run.Bridged <= run.Bad)
            {
                spans.Add(new DamagedSpan(run.Start, run.End - run.Start));
            }
            else if (run.Blank > 0)
            {
                spans.Add(new DamagedSpan(run.BlankStart, run.BlankLength));
            }
        }

        return spans;
    }

    private void Close()
    {
        if (_current.Bad > 0)
        {
            _runs.Add(_current);
            _current = default;
        }
    }

    private struct Run
    {
        public TimeSpan Start;
        public TimeSpan End;
        public TimeSpan BlankStart;
        public TimeSpan BlankLength;
        public int Blank;
        public int Broken;
        public int Bridged;

        public readonly int Bad => Blank + Broken;
    }
}
