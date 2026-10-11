using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ExileCore2.PoEMemory.Components;
using ExileCore2.PoEMemory.MemoryObjects;
using ExileCore2.Shared.Enums;
using ExileCore2.Shared.Helpers;
using GameOffsets2;
using GameOffsets2.Native;
using Newtonsoft.Json;
using Vector2 = System.Numerics.Vector2;

namespace Radar;

public partial class Radar
{
    private Func<Vector2, Action<List<Vector2i>>, CancellationToken, Task> _addRouteAction;
    private Func<Color> _getColor;

    private void LoadTargets()
    {
        var fileText = File.ReadAllText(Path.Combine(DirectoryFullName, "targets.json"));
        _targetDescriptions = JsonConvert.DeserializeObject<ConcurrentDictionary<string, List<TargetDescription>>>(fileText);
    }

    private void RestartPathFinding()
    {
        StopPathFinding();
        StartPathFinding();
    }

    private void StartPathFinding()
    {
        if (Settings.PathfindingSettings.ShowPathsToTargetsOnMap)
        {
            var e = RainbowColors.GetEnumerator();
            _getColor = () =>
            {
                if (!e.MoveNext())
                {
                    e = RainbowColors.GetEnumerator();
                    if (!e.MoveNext())
                    {
                        return Color.Green;
                    }
                }

                return e.Current;
            };
            var pf = new PathFinder(_processedTerrainData, new[] { 1, 2, 3, 4, 5 });
            _addRouteAction = (point, callback, cancellationToken) => Task.Run(() => FindPath(pf, point, callback, cancellationToken), cancellationToken);
            foreach (var group in _clusteredTargetLocations
                         .SelectMany(x => x.Value.Locations.Select(loc=>(loc, x.Value.Target)))
                         .GroupBy(x => x.loc, x=>x.Target))
            {
                AddRoute(group.Key, group.ToList(), null);
            }
        }
    }

    private void AddRoute(Vector2 target, List<TargetDescription> targetDescriptions, Entity entity)
    {
        if (_addRouteAction == null)
        {
            // Pathfinding has not started for this area yet, so there is nothing to add a route to
            // and _getColor is still null. StartPathFinding adds routes for every known location,
            // so this one is not lost. Without this, an entity arriving between an area change and
            // StartPathFinding threw out of EntityAdded.
            return;
        }

        var color = _getColor();

        Color GetWorldColor() => Settings.PathfindingSettings.WorldPathSettings.UseRainbowColorsForPaths
            ? color
            : Settings.PathfindingSettings.WorldPathSettings.DefaultPathColor;

        Color GetMapColor() => Settings.PathfindingSettings.UseRainbowColorsForMapPaths
            ? color
            : Settings.PathfindingSettings.DefaultMapPathColor;

        var routes = _routes;

        var cancellationToken = _findPathsCts.Token;
        if (targetDescriptions.Any(x => x.TargetType == TargetType.Entity) && entity != null)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancellationToken = cts.Token;

            async Task CheckEntity()
            {
                while (!IsRouteFinished(entity))
                {
                    await Task.Delay(100, cancellationToken);
                }

                await cts.CancelAsync();
                routes.Remove(target, out _);
            }

            _ = CheckEntity();
        }

        AddRoute(target, path =>
        {
            if (path != null)
            {
                Func<Color> customColorFunc = null;
                if (targetDescriptions.FirstOrDefault(x => x.Color != null)?.Color is { } colorText)
                {
                    var color = ConvertHelper.FromAbgr(uint.Parse(colorText, NumberStyles.HexNumber));
                    customColorFunc = () => color;
                }

                var rd = new RouteDescription
                {
                    Path = path, 
                    MapColor = customColorFunc ?? GetMapColor,
                    WorldColor = customColorFunc ?? GetWorldColor
                };
                routes.AddOrUpdate(target, rd, (_, _) => rd);
            }
        }, cancellationToken);
    }

    // A ritual altar is not a chest: it keeps a valid entity for the whole map after its ritual
    // has been run, and carries no Chest component to report that it is finished, so its
    // completion has to be read off the state machine instead.
    private const string RitualRunePathPrefix = "Metadata/Terrain/Leagues/Ritual/RitualRune";
    private const string CurrentStateName = "current_state";
    // current_state, traced through one altar's whole life in a map:
    //   0  the pack around the altar is still alive and it cannot be clicked
    //   1  the pack is dead, interaction_enabled flips to 1, the ritual can be started
    //   2  the ritual is running
    //   3  the ritual is done, the zone's rituals_completed has gone up, and the altar
    //      reports isTargetable false
    // Only 3 should drop the route. States 0 and 2 are both unclickable but still worth
    // walking to, so keying removal on clickability instead would erase the path exactly
    // when it is most useful.
    private const int RitualRuneCompletedState = 3;

    /// <summary>
    /// Whether the route to an entity target should be retired.
    /// </summary>
    /// <remarks>
    /// For most targets an entity that has gone invalid is gone for good, so the original rule --
    /// invalid, or an opened chest -- still holds. A ritual altar breaks it: the client only keeps
    /// entities within roughly 250 grid units per axis, and a map's altars sit far enough apart
    /// that walking to one unloads the others. Retiring on invalidity there deletes the route to
    /// every altar except the one being stood on, and <see cref="Radar.EntityAdded"/> will not
    /// rebuild it when the altar loads again, because its position is already known. So an altar
    /// is retired only on a positively observed completed state.
    /// </remarks>
    private bool IsRouteFinished(Entity entity)
    {
        if (entity.Path.StartsWith(RitualRunePathPrefix, StringComparison.Ordinal))
        {
            return IsRitualAltarSpent(entity.Id);
        }

        return !entity.IsValid || entity.GetComponent<Chest>()?.IsOpened == true;
    }

    /// <summary>
    /// Reads an altar out of the live entity list by id instead of trusting the reference the
    /// route was created with, which goes invalid every time the player walks out of range. Entity
    /// ids survive that unload, so they identify the altar across it where the reference does not.
    /// </summary>
    /// <returns>
    /// False when the altar is not currently loaded: out of range is unobservable, not finished.
    /// </returns>
    private bool IsRitualAltarSpent(uint entityId)
    {
        foreach (var entity in GameController.EntityListWrapper.ValidEntitiesByType[EntityType.Terrain])
        {
            if (entity.Id == entityId)
            {
                return GetState(entity, CurrentStateName) is RitualRuneCompletedState;
            }
        }

        return false;
    }

    /// <summary>
    /// One named state off an entity's state machine, or null when the entity has no state
    /// machine or does not carry that state.
    /// </summary>
    private static int? GetState(Entity entity, string stateName)
    {
        var states = entity.GetComponent<StateMachine>()?.States;
        if (states == null)
        {
            return null;
        }

        foreach (var state in states)
        {
            if (state.Name == stateName)
            {
                return (int)state.Value;
            }
        }

        return null;
    }

    private Task AddRoute(Vector2 target, Action<List<Vector2i>> callback, CancellationToken cancellationToken)
    {
        if (_addRouteAction == null)
        {
            return Task.FromException(new Exception("Pathfinding wasn't started yet"));
        }

        return _addRouteAction(target, callback, cancellationToken);
    }

    private void StopPathFinding()
    {
        _findPathsCts.Cancel();
        _findPathsCts = new CancellationTokenSource();
        _routes = new ConcurrentDictionary<Vector2, RouteDescription>();
        _addRouteAction = null;
    }

    private async Task WaitUntilPluginEnabled(CancellationToken cancellationToken)
    {
        while (!Settings.Enable)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
        }
    }

    private async Task FindPath(PathFinder pf, Vector2 point, Action<List<Vector2i>> callback, CancellationToken cancellationToken)
    {
        var playerPosition = GetPlayerPosition();
        foreach (var elem in pf.RunFirstScan(new Vector2i((int)playerPosition.X, (int)playerPosition.Y), new Vector2i((int)point.X, (int)point.Y)))
        {
            await WaitUntilPluginEnabled(cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (elem.Any())
            {
                callback(elem);
            }
        }

        while (true)
        {
            await WaitUntilPluginEnabled(cancellationToken);
            var newPosition = GetPlayerPosition();
            if (playerPosition == newPosition)
            {
                await Task.Delay(100, cancellationToken);
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            playerPosition = newPosition;
            var path = pf.FindPath(new Vector2i((int)playerPosition.X, (int)playerPosition.Y), new Vector2i((int)point.X, (int)point.Y));
            callback(path);
        }
    }

    private ConcurrentDictionary<string, List<Vector2i>> GetTargets()
    {
        return new ConcurrentDictionary<string, List<Vector2i>>(GetTileTargets()
            .ToLookup(x => x.Key, x => x.Value)
            .ToDictionary(x => x.Key, x => x.SelectMany(v => v).ToList()));
    }

    //private Dictionary<string, List<Vector2i>> GetEntityTargets()
    //{
    //    return GameController.Entities.Where(x => x.HasComponent<Positioned>()).Where(x => _currentZoneTargetEntityPaths.ContainsKey(x.Path))
    //        .ToLookup(x => x.Path, x => x.GetComponent<Positioned>().GridPosNum.Truncate())
    //        .ToDictionary(x => x.Key, x => x.ToList());
    //}

    private Dictionary<string, List<Vector2i>> GetTileTargets()
    {
        var list = GameController.IngameState.Data.Tiles.Select(x => (x.Name, x.Coordinate));
        if (Settings.PathfindingSettings.IncludeTilePathsAsTargets)
        {
            list = list.Concat(GameController.IngameState.Data.Tiles.Select(x => (x.Path, x.Coordinate)));
        }

        return list.Where(x => !string.IsNullOrEmpty(x.Name))
            .GroupBy(x => x.Name)
            .ToDictionary(x => x.Key, x => x.Select(p => p.Coordinate).Distinct().ToList());
    }

    private bool IsDescriptionInArea(string descriptionAreaPattern)
    {
        return GameController.Area.CurrentArea.Area.RawName.Like(descriptionAreaPattern);
    }

    private IEnumerable<TargetDescription> GetTargetDescriptionsInArea()
    {
        return _targetDescriptions.Where(x => IsDescriptionInArea(x.Key)).SelectMany(x => x.Value);
    }

    private ConcurrentDictionary<string, TargetLocations> ClusterTargets()
    {
        var tileMap = new ConcurrentDictionary<string, TargetLocations>();
        Parallel.ForEach(_targetDescriptionsInArea.Values, new ParallelOptions { MaxDegreeOfParallelism = 1 }, target =>
        {
            var locations = ClusterTarget(target);
            if (locations != null)
            {
                tileMap[target.EqualityId] = locations;
            }
        });
        return tileMap;
    }

    private IReadOnlyCollection<Vector2i> GetLocationsFromTilePattern(string tilePattern, string[] rooms)
    {
        var regex = tilePattern.ToLikeRegex();
        var locations = _allTargetLocations.Where(x => regex.IsMatch(x.Key)).SelectMany(x => x.Value).ToList();
        if (rooms != null)
        {
            var roomRegexes = rooms.Select(x => x.ToLikeRegex());
            var filteredRooms = _rooms.Where(x => roomRegexes.Any(r => r.IsMatch(x.Key))).SelectMany(x => x.Value).ToList();
            locations = locations.Where(x => filteredRooms.Any(r => x.X >= r.MinX && x.X <= r.MaxX && x.Y >= r.MinY && x.Y <= r.MaxY)).ToList();
        }

        return locations;
    }

    private TargetLocations ClusterTarget(TargetDescription target)
    {
        var locations = (target.Alternatives ?? []).Prepend(target)
            .Select(tAlt => ClusterTarget(tAlt.Name, tAlt.Rooms, tAlt.ExpectedCount))
            .FirstOrDefault(x => x != null);
        if (locations == null) return null;
        return new TargetLocations
        {
            Locations = locations,
            Target = target,
        };
    }

    private Vector2[] ClusterTarget(string targetName, string[] rooms, int expectedCount)
    {
        var tileList = GetLocationsFromTilePattern(targetName, rooms);
        if (tileList is not { Count: > 0 })
        {
            return null;
        }

        var clusterIndexes = KMeans.Cluster(tileList.Select(x => new Vector2d(x.X, x.Y)).ToArray(), expectedCount);
        var resultList = new List<Vector2>();
        foreach (var tileGroup in tileList.Zip(clusterIndexes).GroupBy(x => x.Second))
        {
            var v = new Vector2();
            var count = 0;
            foreach (var (vector, _) in tileGroup)
            {
                var mult = IsGridWalkable(vector) ? 100 : 1;
                v += vector * mult;
                count += mult;
            }

            v /= count;
            var replacement = tileGroup.Select(tile => new Vector2i(tile.First.X, tile.First.Y))
                .Where(IsGridWalkable)
                .OrderBy(x => (x - v).LengthSquared())
                .Select(x => (Vector2i?)x)
                .FirstOrDefault();
            if (replacement != null)
            {
                v = replacement.Value;
            }

            if (!IsGridWalkable(v.Truncate()))
            {
                v = GetAllNeighborTiles(v.Truncate()).First(IsGridWalkable);
            }

            resultList.Add(v);
        }

        var locations = resultList.Distinct().ToArray();
        return locations;
    }

    private bool IsGridWalkable(Vector2i tile)
    {
        return _processedTerrainData[tile.Y][tile.X] is 5 or 4;
    }

    private IEnumerable<Vector2i> GetAllNeighborTiles(Vector2i start)
    {
        foreach (var range in Enumerable.Range(1, 100000))
        {
            var xStart = Math.Max(0, start.X - range);
            var yStart = Math.Max(0, start.Y - range);
            var xEnd = Math.Min(_areaDimensions.Value.X, start.X + range);
            var yEnd = Math.Min(_areaDimensions.Value.Y, start.Y + range);
            for (var x = xStart; x <= xEnd; x++)
            {
                yield return new Vector2i(x, yStart);
                yield return new Vector2i(x, yEnd);
            }

            for (var y = yStart + 1; y <= yEnd - 1; y++)
            {
                yield return new Vector2i(xStart, y);
                yield return new Vector2i(xEnd, y);
            }

            if (xStart == 0 && yStart == 0 && xEnd == _areaDimensions.Value.X && yEnd == _areaDimensions.Value.Y)
            {
                break;
            }
        }
    }
}