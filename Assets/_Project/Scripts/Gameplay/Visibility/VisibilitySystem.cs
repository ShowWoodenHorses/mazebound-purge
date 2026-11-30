using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Purge.Core.Grid;
using Purge.Core.Level;
using Purge.Core.Visibility;
using Purge.Gameplay.Doors;
using Purge.Gameplay.Level;
using Purge.Gameplay.Player;

namespace Purge.Gameplay.Visibility
{
    /// <summary>
    /// Blockers of the running level for lines (ТЗ §55, §70): cells with any of the given <see cref="CellFlags"/>
    /// (sight by default: walls and sight-blocking obstacles; bullets: walls and obstacles that stop bullets) and
    /// closed doors; outside the grid blocks.
    /// </summary>
    public readonly struct LevelOpacity : IGridOpacity
    {
        private readonly LevelGrid _grid;
        private readonly DoorSystem _doors;
        private readonly CellFlags _blockers;
        private readonly GridPosition? _ignoredWall;

        public LevelOpacity(LevelGrid grid, DoorSystem doors, CellFlags blockers = CellFlags.BlocksSight,
            GridPosition? ignoredWall = null)
        {
            _grid = grid;
            _doors = doors;
            _blockers = blockers;
            _ignoredWall = ignoredWall;
        }

        /// <summary>What stops bullets, grenades and melee reach.</summary>
        public static LevelOpacity ForBullets(LevelGrid grid, DoorSystem doors) => new LevelOpacity(grid, doors, CellFlags.BlocksBullets);

        public bool IsOpaque(GridPosition position)
        {
            if (position == _ignoredWall) return false;
            if (!_grid.IsInside(position)) return true;
            if (_grid.Has(position, _blockers)) return true;
            return _grid.GetCell(position) == CellType.Door && !_doors.IsOpenAt(position);
        }
    }

    /// <summary>
    /// VisibleCells of the player (ТЗ §53–56, §106): 11×11 around the player's cell plus line of sight.
    /// Recalculated only on events — the player spawned, PlayerCellChanged, a door in the window opened or closed —
    /// never per frame. Knows nothing about views: <c>VisibilityController</c> applies the result.
    /// Visibility only hides views; AI and simulation ignore it (ТЗ §57).
    /// </summary>
    public sealed class VisibilitySystem : ILevelLoadStep, IDisposable
    {
        private readonly LevelGrid _grid;
        private readonly DoorSystem _doors;
        private readonly PlayerSystem _player;
        private readonly FieldOfView _fieldOfView;
        private bool _subscribed;

        public VisibilitySystem(LevelGrid grid, DoorSystem doors, PlayerSystem player)
        {
            _grid = grid;
            _doors = doors;
            _player = player;
            _fieldOfView = new FieldOfView(grid.Width, grid.Height);
        }

        public LevelLoadStage Stage => LevelLoadStage.InitializeVisibility;

        /// <summary>View radius in cells (window 2·radius+1).</summary>
        /// <summary>The game's view radius (ТЗ: about 21×21, decision 2026-10-14).</summary>
        public const int DefaultRadius = 10;

        public int Radius { get; private set; } = DefaultRadius;

        /// <summary>Cost of the last recalculation, milliseconds (diagnostics, stress test).</summary>
        public float LastComputeMs { get; private set; }

        /// <summary>Changes the view radius (stress test; later — view upgrades) and recalculates.</summary>
        public void SetRadius(int radius)
        {
            if (radius < 1) throw new ArgumentOutOfRangeException(nameof(radius), radius, null);
            if (radius == Radius) return;
            Radius = radius;
            Recalculate();
        }

        /// <summary>False until the player spawned: then nothing is visible.</summary>
        public int Floor => _player.Floor;

        public bool HasResult => _fieldOfView.HasResult;

        public IReadOnlyList<GridPosition> VisibleCells => _fieldOfView.VisibleCells;

        /// <summary>How many times visibility was calculated (diagnostics and tests).</summary>
        public int RecalculationCount { get; private set; }

        /// <summary>Raised after every recalculation; <see cref="VisibleCells"/> holds the new result.</summary>
        public event Action Changed;

        /// <summary>Strict visibility (11×11 + LOS): objects — zombies, pickups, doors — follow it (ТЗ §54).</summary>
        public bool IsVisible(GridPosition cell) => _fieldOfView.IsVisible(cell);

        /// <summary>Cells whose static geometry is shown: visible cells plus one-cell gaps between them, so the fog
        /// has no single-cell holes. Never used for objects.</summary>
        public IReadOnlyList<GridPosition> RevealedCells => _fieldOfView.RevealedCells;

        public bool IsRevealed(GridPosition cell) => _fieldOfView.IsRevealed(cell);

        public UniTask ExecuteAsync(CancellationToken cancellation)
        {
            if (!_subscribed)
            {
                _player.Spawned += Recalculate;
                _player.CellChanged += OnPlayerCellChanged;
                _doors.DoorChanged += OnDoorChanged;
                _subscribed = true;
            }

            if (_player.IsSpawned)
                Recalculate();
            return UniTask.CompletedTask;
        }

        public void Recalculate()
        {
            if (!_player.IsSpawned)
                return;

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            _fieldOfView.Compute(_player.Cell, Radius, new LevelOpacity(_grid, _doors));
            LastComputeMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 /
                                    System.Diagnostics.Stopwatch.Frequency);
            RecalculationCount++;
            Changed?.Invoke();
        }

        public void Dispose()
        {
            if (!_subscribed) return;
            _player.Spawned -= Recalculate;
            _player.CellChanged -= OnPlayerCellChanged;
            _doors.DoorChanged -= OnDoorChanged;
            _subscribed = false;
        }

        private void OnPlayerCellChanged(GridPosition from, GridPosition to) => Recalculate();

        private void OnDoorChanged(DoorData door, bool open)
        {
            // A door outside the window cannot change what the player sees.
            if (HasResult && FieldOfView.Window(_fieldOfView.Origin, Radius, _grid.Width, _grid.Height).Contains(door.Position))
                Recalculate();
        }
    }
}
