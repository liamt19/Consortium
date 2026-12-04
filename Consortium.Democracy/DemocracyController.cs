#define TEMP

using Consortium.Core;
using Consortium.Core.Misc;
using Consortium.Core.UCI;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using System.Xml.Linq;

namespace Consortium.Democracy;

public class DemocracyController : Controller
{
    private readonly Stopwatch _goTimer = Stopwatch.StartNew();

    private const DemocracySelectionStrategy _selectionStrategy = DemocracySelectionStrategy.PreferPrevious;
    private HashSet<string> _previouslySelectedKeys = [];
    private readonly IOBarrier _ioBarrier;

    private volatile Dictionary<string, string> _bestmoves = [];
    private volatile uint _currentGeneration = GenerationNone;
    private readonly ConcurrentDictionary<uint, GenerationState> _generationStates = [];

    private readonly int _bestMovesNeeded;

    private Engine? Leader => _engines.FirstOrDefault();

    public DemocracyController()
    {
        double engFrac = Math.Clamp(EngineConfigs.DemocracyBestmoveFraction, 0.01, 1.00);
        engFrac = Math.Floor(engFrac * _engineCount); // 0.99 means all except for one
        _bestMovesNeeded = Math.Max((int)engFrac, 1);

        _ioBarrier = new IOBarrier(_engineCount);
    }

    public override void ProcessInput(string command)
    {
        if (string.IsNullOrEmpty(command))
        {
            Log();
            return;
        }

        if (command.EqualsIgnoreCase("uci"))
        {
            var mpv = _engines.Select(e => e.Name).Select((name, idx) => $"{name}={idx + 1}");
            Log($"info string hashfull keys -> {string.Join(", ", mpv)}");
            Log($"info string strategy is {_selectionStrategy}");
        }

        SendToAll(command);
    }


    protected override void ResetOutputData(string? command = null)
    {
        if (_depthReached != null)
        {
            foreach (var bitarr in _depthReached)
            {
                bitarr.SetAll(false);
            }
        }
        
        if (_depthBuckets != null)
        {
            foreach (var bucket in _depthBuckets)
                bucket.Clear();
        }
    }

    protected override void DoSendCommand(string command, bool printSend = true)
    {
        if (command.StartsWithIgnoreCase("go "))
        {
            DoSendGo(command);
            return;
        }

        if (command.StartsWithIgnoreCase("ucinewgame"))
        {
            //_generationStates.Clear();
            for (uint i = 1; i < _currentGeneration; i++)
                _generationStates[i] = GenerationState.Active;

            _currentGeneration = GenerationNone;
        }

        if (command == "isready")
        {
            _ioBarrier.AddBarrier("isready", "readyok", () =>
            {
                Log($"readyok");
            });
        }

        Parallel.ForEach(_engines, eng =>
        {
            LogVerbose($"info string {eng} ---> sending {command}");
            eng.SendCommand(command, printSend: false);
        });
    }

    protected override void StartTasks(string? command = null)
    {
        if (_ioHandlerTask != null && !_ioHandlerTask.IsCompleted)
            return;

        _ioHandlerTokenSource.Dispose();
        _ioHandlerTokenSource = new();

        _ioHandlerTask = Task.Run(() => IOHandlerTaskProc(_ioHandlerTokenSource.Token));
    }


    private async Task IOHandlerTaskProc(CancellationToken token)
    {
        if (Leader is null) return;
        var leaderName = Leader!.Name;

        _generationStates[GenerationNone] = GenerationState.Active;

        var channelStream = _dataChannel.Reader.ReadAllAsync(token);
        await foreach (var (engine, gen, uc) in channelStream)
        {
            LogVerbose($"info string g{_currentGeneration} msg={gen}={_generationStates[gen]} from {engine} ignore {(gen != _currentGeneration || _generationStates[gen] == GenerationState.Completed)} -> {uc.Line}");
            bool wasExpected = _ioBarrier.Arrive(engine, uc.Line);

            // discard output that's old or uneeded
            if (gen != _currentGeneration || _generationStates[gen] == GenerationState.Completed)
                continue;

            int d = uc.Depth;
            if (uc.ShouldIncDepth && d <= MaxDepth)
            {
                int engIdx = _engineToIndex[engine];
                _depthBuckets[d].Add((string.Empty, uc));

                // First arrival for this engine at this depth, and every other one has also made it here?
                if (_depthReached[d].Arrive(engIdx) && _depthReached[d].HasAllSet())
                {
                    Log(GetOutputForDepth(d));
                }
            }

            if (uc.IsBestmove)
            {
                _bestmoves[engine] = uc.Bestmove;

#if TEMP
                LogVerbose($"info string {engine} bm {uc.Bestmove} is {_bestmoves.Count} of {_bestMovesNeeded} needed");
#endif
                // Once we've got enough bestmoves to make a decision about which to respond with
                if (_bestmoves.Count >= _bestMovesNeeded)
                {
                    UponAllBestmovesReceived();
                }
            }

            // Print all non-uci related stuff from the leader
            if (!uc.IsInfo && !uc.IsBestmove && !wasExpected && engine == leaderName)
            {
                Log(uc.Line);
            }

#if TEMP
            if (!uc.IsInfo && !wasExpected && engine != leaderName)
            {
                LogVerbose($"info string {engine} ---> {uc.Line}");
            }
#endif

        }
    }


    private void DoSendGo(string command)
    {
        _goTimer.Restart();

        var newGen = Interlocked.Increment(ref _currentGeneration);
        _generationStates[newGen] = GenerationState.Active;

        _engines.ForEach(eng => eng.SendCommand(command, generation: newGen, printSend: false));
    }

    private void UponAllBestmovesReceived()
    {
        _generationStates[_currentGeneration] = GenerationState.Completed;

        LogVerbose($"info string g{_currentGeneration} sending implicit stop");
        _engines.ForEach(eng => eng.SendCommand("stop", generation: _currentGeneration, printSend: false));

        if (!HasFinalOutputSafe(_bestmoves, out var finalOutput))
            Log(finalOutput);

        Log($"bestmove {GetBestmoveToSend(_bestmoves)}");

        _bestmoves.Clear();
    }



    private string GetOutputForDepth(int printedDepth)
    {
        var infos = _depthBuckets[printedDepth].Select(x => x.Item2);
        var bestGrouping = infos
            .GroupBy(x => x.PVFirst)
            .MaxBy(g => g.Count());

        // Most agreed-upon PV
        var bestOutput = bestGrouping.First();

        var agreed = bestGrouping.Count();

        ulong totalNodes = 0;
        foreach (var info in infos)
            totalNodes += info.Nodes;

        var time = (long)Math.Max(1.0, _goTimer.Elapsed.TotalMilliseconds);
        var nps = (long)(totalNodes / (time / 1000.0));

        var sb = new StringBuilder(256);
        sb.Append("info")
          .Append(" depth ").Append(bestOutput.Depth)
          .Append(" seldepth ").Append(bestOutput.SelDepth)
          .Append(" score ").Append(bestOutput.RawScore)
          .Append(" nodes ").Append(totalNodes)
          .Append(" time ").Append(time)
          .Append(" nps ").Append(nps)
          .Append(" hashfull ").Append(bestOutput.Hashfull)
          .Append(" tbhits ").Append(agreed)
          .Append(" pv ").Append(bestOutput.PV);

        return sb.ToString();
    }

    private bool HasFinalOutputSafe(Dictionary<string, string> bestmoves, out string toSend)
    {
        int depthToUse = _depthBuckets.LastIndexOf(b => b.Count >= (_engineCount / 2));

        try
        {
            toSend = GetOutputForDepth(depthToUse);
            return false;
        }
        catch (Exception) { }

        if (depthToUse <= DepthNone)
        {
            Log($"info string Printed depth is {depthToUse} :(");
        }
        
        var time = (long)Math.Max(1.0, _goTimer.Elapsed.TotalMilliseconds);
        var pvMove = bestmoves.First().Value;
        toSend = $"info depth 1 seldepth 1 score 0 nodes {bestmoves.Count} time {time} nps 1 pv {pvMove}";
        return false;
    }

    private string GetBestmoveToSend(Dictionary<string, string> bestmoves)
    {
        var groups = bestmoves
            .GroupBy(kvp => kvp.Value)
            .Select(g => new
            {
                Value = g.Key,
                Count = g.Count(),
                Keys = g.Select(kvp => kvp.Key).ToHashSet()
            })
            .ToList();

        var groupStrs = "{" + string.Join(", ", groups.Select(g => g.Value + ": " + g.Keys.Stringify())) + "}";
        Log($"info string groups are {groupStrs}");

        int majorityGroup = groups.Max(g => g.Count);
        var tiedGroups = groups.Where(g => g.Count == majorityGroup).ToList();

        var groupToUse = groups[Random.Shared.Next(0, groups.Count)];

        if (tiedGroups.Count == 1)
        {
            Log($"info string simple majority group is {tiedGroups[0].Keys.Stringify()}");
        }
        else if (_selectionStrategy == DemocracySelectionStrategy.PreferLeader)
        {
            // If one of the tied groups has the leader in it, use that group.

            var leaderSet = tiedGroups.FirstOrDefault(g => g.Keys.Contains(Leader.Name));
            if (leaderSet != null)
            {
                groupToUse = leaderSet;
                Log($"info string preferring leader group is {groupToUse.Keys.Stringify()}");
            }
        }
        else if (_selectionStrategy == DemocracySelectionStrategy.PreferPrevious)
        {
            // Use the group with the most engines that were in the winning group last time

            var newSet = tiedGroups
                .OrderByDescending(g => g.Keys.Intersect(_previouslySelectedKeys).Count())
                .First();

            groupToUse = newSet;
            Log($"info string prev group was {_previouslySelectedKeys.Stringify()}, now {groupToUse.Keys.Stringify()}");
        }
        else
        {
            Log($"info string random group is {groupToUse.Keys.Stringify()}");
        }

        _previouslySelectedKeys = groupToUse.Keys;
        return groupToUse.Value;
    }

}
