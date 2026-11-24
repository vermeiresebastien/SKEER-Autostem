using System;
using System.Collections.Generic;
using System.Linq;

namespace StemForge.Cli;

/// <summary>
/// The command line, read once, with the tokens remembered.
///
/// The CLI used to read options by searching the raw array for a name on every call
/// (<c>Array.IndexOf</c>), which made three silences possible at once: a switch that matched no
/// reader stayed in the array and was never looked at - <c>--dst</c> instead of <c>--dest</c> ran a
/// full batch into the folder the settings remembered, and a <c>--work</c> promised by the usage
/// text went unread - and a track could be taken from the destination's value because it was the
/// first token that did not start with <c>--</c>.
///
/// So a token is not made valid here by its spelling: it is valid because a reader consumed it, and
/// <see cref="RejectUnconsumedSwitches"/> refuses whatever is left. That is what makes a documented
/// but ignored switch impossible to add quietly - an option nobody reads is an option that gets
/// named on stderr.
/// </summary>
public sealed class CliArguments
{
    private readonly string[] _tokens;
    private readonly HashSet<int> _consumed = [];

    private CliArguments(string[] tokens) => _tokens = tokens ?? [];

    public static CliArguments For(string[] tokens) => new(tokens);

    /// <summary>
    /// The value that belongs to <paramref name="name"/>, as <c>--name VALUE</c> or
    /// <c>--name=VALUE</c>, or <c>null</c> when the switch was not given.
    ///
    /// A name that was given without a readable value throws instead of returning <c>null</c>. That
    /// rule came from a probe run as <c>--mode post --close</c>, which reported a clean result having
    /// closed nothing: reading a valueless switch as "not given" turns a mistake into a default, and
    /// evidence is not allowed to be an accident. Two different values for one option is not a choice
    /// this code gets to make either.
    /// </summary>
    public string? Value(string name)
    {
        var hits = Hits(name);
        if (hits.Count == 0) return null;

        var given = hits.Where(hit => hit.Value is not null).ToList();
        if (given.Count == 0)
            throw new ArgumentException(
                hits[0].Neighbor is null
                    ? $"'{name}' needs a value, and it was the last argument"
                    : $"'{name}' needs a value, not another switch ('{hits[0].Neighbor}')");

        var value = given[0].Value!;
        var conflict = given.FirstOrDefault(hit => hit.Value != value);
        if (conflict.Value is not null)
            throw new ArgumentException(
                $"'{name}' was given twice with different values ('{value}' and '{conflict.Value}')");

        foreach (var hit in hits)
        {
            _consumed.Add(hit.NameIndex);

            // The separate-token form spends its own value too, so that the folder named after
            // --dest cannot also be counted as a track to separate. The '=' form is one token and
            // has already been consumed whole - that split is the whole reason both spellings
            // were accepted here.
            if (hit.Value is not null && hit.NameIndex + 1 < _tokens.Length
                && string.Equals(_tokens[hit.NameIndex], name, StringComparison.Ordinal))
                _consumed.Add(hit.NameIndex + 1);
        }

        return value;
    }

    /// <summary>
    /// Whether a switch that takes no value was given. Kept apart from <see cref="Value"/> on
    /// purpose: reading a flag through the value accessor is what made a trailing one invisible,
    /// because the token after it belongs to something else or to nothing.
    /// </summary>
    public bool Flag(string name)
    {
        var found = false;
        for (var index = 0; index < _tokens.Length; index++)
        {
            if (!string.Equals(_tokens[index], name, StringComparison.Ordinal)) continue;
            _consumed.Add(index);
            found = true;
        }

        return found;
    }

    /// <summary>
    /// The tokens that are neither switches nor already spent as someone's value - the input files.
    /// Call this after every <see cref="Value"/> read, otherwise a destination folder is offered up
    /// as a track to separate.
    /// </summary>
    public IReadOnlyList<string> Positionals() =>
        _tokens.Where((token, index) => !IsSwitch(token) && !_consumed.Contains(index)).ToArray();

    /// <summary>
    /// Refuse the first switch no reader asked for, naming the token. Call it once the verb has read
    /// everything it reads and before it has touched a queue, a folder or Ableton Live.
    /// </summary>
    public void RejectUnconsumedSwitches(string verb)
    {
        var unread = _tokens
            .Select((token, index) => (token, index))
            .Where(pair => IsSwitch(pair.token) && !_consumed.Contains(pair.index))
            .Select(pair => pair.token)
            .FirstOrDefault();
        if (unread is null) return;

        throw new ArgumentException(
            $"'{unread}' is not a switch autostem {verb} reads. It would have been passed on without "
            + $"effect, so it is refused here instead. Run 'autostem --help' to see what {verb} takes.");
    }

    private List<(int NameIndex, string? Value, string? Neighbor)> Hits(string name)
    {
        var found = new List<(int, string?, string?)>();
        for (var index = 0; index < _tokens.Length; index++)
        {
            var token = _tokens[index];
            if (string.Equals(token, name, StringComparison.Ordinal))
            {
                var next = index + 1;
                found.Add(next >= _tokens.Length
                    ? (index, null, null)
                    : IsSwitch(_tokens[next]) ? (index, null, _tokens[next]) : (index, _tokens[next], null));
            }
            else if (token.StartsWith(name + "=", StringComparison.Ordinal))
            {
                // An empty value is handed to the verb rather than turned into "not given": --dest=
                // means the operator meant to name a folder and typed none, and the verb already
                // says so.
                found.Add((index, token[(name.Length + 1)..], null));
            }
        }

        return found;
    }

    private static bool IsSwitch(string token) =>
        token.StartsWith("--", StringComparison.Ordinal) || token.StartsWith("/", StringComparison.Ordinal);
}
