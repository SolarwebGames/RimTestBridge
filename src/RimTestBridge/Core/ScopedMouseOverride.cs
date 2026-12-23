using System;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

public static class ScopedMouseOverride
{
    public static IntVec3? MapCell { get; private set; }
    public static Vector3? MapPosition { get; private set; }
    public static PlanetTile? WorldTile { get; private set; }

    public static IDisposable WithMapCell(IntVec3 cell)
    {
        var prevCell = MapCell;
        var prevPos = MapPosition;
        MapCell = cell;
        MapPosition = cell.ToVector3Shifted();
        return new Scope(() =>
        {
            MapCell = prevCell;
            MapPosition = prevPos;
        });
    }

    public static IDisposable WithWorldTile(PlanetTile tile)
    {
        var prev = WorldTile;
        WorldTile = tile;
        return new Scope(() => WorldTile = prev);
    }

    private sealed class Scope : IDisposable
    {
        private Action? onDispose;
        public Scope(Action onDispose) => this.onDispose = onDispose;
        public void Dispose()
        {
            onDispose?.Invoke();
            onDispose = null;
        }
    }
}
