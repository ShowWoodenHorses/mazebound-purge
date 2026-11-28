using System;
using Purge.Application.Save;
using Purge.Presentation.UI.Shapes;
using Purge.Presentation.UI.Style;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace Purge.Presentation.UI.Touch
{
    /// <summary>Paints the touch weapon slots, throwable, attack and interaction buttons.</summary>
    public sealed class TouchAttackCluster : MonoBehaviour
    {
        private const int MaxTicks = 12;
        private const float TickEdgeInset = 8f;
        private static readonly Color ButtonLine = new Color(0.64f, 0.71f, 0.65f);
        private static readonly Color ButtonFill = new Color(0.08f, 0.12f, 0.09f);
        private static readonly Color ActiveFill = new Color(0.16f, 0.15f, 0.08f);

        [Serializable]
        private sealed class SlotView
        {
            public UiShape Shape;
            public Image Icon;
            public Sprite Fallback;

            [Tooltip("Progress bar on the bottom edge of the slot.")]
            public UiShape Reload;

            [Tooltip("Magazine ticks along the outside of the slot's top edge.")]
            public UiShape[] Ticks;

            [Tooltip("Rounds left in reserve.")]
            public TMP_Text Reserve;

            [NonSerialized] public WeaponSlotState State;
            [NonSerialized] public TouchPress Press;
            [NonSerialized] public int PlacedTicks = -1;
            [NonSerialized] public int ShownReserve = int.MinValue;
        }

        [SerializeField] private UiStyle _style;

        [Tooltip("Mirrored (scale x = -1) in the left-handed layout.")]
        [SerializeField] private RectTransform _content;

        [SerializeField] private UiShape _attack;
        [SerializeField] private RectTransform _aimArea;
        [SerializeField] private RectTransform _slots;

        [Tooltip("Shown only in the Auto scheme: the Attack button and its icon.")]
        [SerializeField] private GameObject[] _attackOnly;

        [Tooltip("The aim stick's quarter (TouchStick on it): shown only in the two-stick scheme.")]
        [SerializeField] private UiShape _aimStick;

        [Tooltip("Weapon slot 1 (LB).")]
        [SerializeField] private SlotView _melee = new SlotView();

        [Tooltip("Weapon slot 2 (RB).")]
        [SerializeField] private SlotView _ranged = new SlotView();

        [Header("Use")]
        [SerializeField] private UiShape _use;
        [SerializeField] private Image _useIcon;
        [SerializeField] private Sprite _doorIcon;
        [SerializeField] private Sprite _pickUpIcon;
        [SerializeField] private Sprite _vehicleIcon;

        [Tooltip("Shown only on foot: the attack quarter, the slots, the throwable (and their icons).")]
        [SerializeField] private GameObject[] _combatOnly;

        [Tooltip("Shown only while driving (stage 9a): the Gas and Brake buttons.")]
        [SerializeField] private GameObject[] _driveOnly;

        [SerializeField] private UiShape _gas;
        [SerializeField] private UiShape _brake;

        [Header("Throwable slot (LT)")]
        [SerializeField] private UiShape _throw;
        [SerializeField] private Image _throwIcon;
        [SerializeField] private TMP_Text _throwCount;
        [SerializeField] private Sprite _throwIconFallback;

        private UseTarget _useTarget;
        private TouchScheme _scheme;
        private bool _driving;
        private bool _editing;
        private WeaponSlotState _throwState;
        private TouchPress _throwPress;
        private bool _mirrored;
        private TouchPress _attackPress;
        private TouchPress _usePress;
        private TouchPress _gasPress;
        private TouchPress _brakePress;
        private int _shownThrowCount = int.MinValue;

        private void Awake()
        {
            _attackPress = Watch(_attack);
            _melee.Press = Watch(_melee.Shape);
            _ranged.Press = Watch(_ranged.Shape);
            _usePress = Watch(_use);
            _throwPress = Watch(_throw);
            _gasPress = Watch(_gas);
            _brakePress = Watch(_brake);
            Refresh();
        }

        private TouchPress Watch(Component target)
        {
            var press = target != null ? target.GetComponent<TouchPress>() : null;
            if (press != null) press.Changed += Refresh;
            return press;
        }

        /// <summary>The aim stick (two sticks) or the Attack button (auto) in the Attack quarter.</summary>
        public void SetScheme(TouchScheme scheme)
        {
            _scheme = scheme;
            ApplyParts();
        }

        /// <summary>Driving a vehicle (stage 9a): Gas and Brake in place of the attack, the slots and the throwable.</summary>
        public void SetDriving(bool driving)
        {
            if (_driving == driving) return;
            _driving = driving;
            ApplyParts();
        }

        public void SetEditing(bool editing)
        {
            _editing = editing;
            ApplyParts();
            Refresh();
        }

        private void ApplyParts()
        {
            var sticks = _scheme == TouchScheme.TwoSticks;
            var driving = _driving && !_editing;
            if (_aimStick != null) _aimStick.gameObject.SetActive(sticks && !driving);
            SetActive(_attackOnly, !sticks && !driving);
            SetActive(_combatOnly, !driving);
            SetActive(_driveOnly, driving);
        }

        private static void SetActive(GameObject[] parts, bool active)
        {
            if (parts == null) return;
            foreach (var part in parts)
                if (part != null) part.SetActive(active);
        }

        /// <summary>The aim stick of the two-stick scheme (null in old scenes).</summary>
        public TouchStick AimStick => _aimStick != null ? _aimStick.GetComponent<TouchStick>() : null;

        public void SetAimSize(float aim, float attackScale)
        {
            if (_aimArea != null) _aimArea.localScale = new Vector3(aim, aim, 1f);
            if (_slots == null) return;

            // Slot size is edited separately from Attack.
            var inverseAttackScale = 1f / attackScale;
            _slots.localScale = new Vector3(inverseAttackScale, inverseAttackScale, 1f);
        }

        public Vector2 DefaultSlotOffset(TouchElement element, float aim, float attackScale)
        {
            if (_scheme != TouchScheme.TwoSticks || _slots == null || AimStick == null) return Vector2.zero;
            // The aim area scales about the cluster corner, moving the ring's rest centre too.
            var centreOffset = _slots.anchoredPosition * ((aim - 1f) * attackScale);
            var radiusGrowth = AimStick.Ring.rect.width * 0.5f * Mathf.Max(0f, aim * attackScale - 1f);
            var outward = element switch
            {
                TouchElement.Melee => Vector2.up,
                TouchElement.Ranged => new Vector2(-1f, 1f),
                _ => Vector2.left,
            };
            return centreOffset + outward * radiusGrowth;
        }

        public void SetMirrored(bool mirrored)
        {
            _mirrored = mirrored;
            if (_content != null) _content.localScale = new Vector3(mirrored ? -1f : 1f, 1f, 1f);
            Unmirror(_melee.Icon);
            Unmirror(_ranged.Icon);
            Unmirror(_melee.Reserve);
            Unmirror(_ranged.Reserve);
            Unmirror(_throwIcon);
            Unmirror(_throwCount);
            Unmirror(_useIcon);
        }

        private void Unmirror(Graphic graphic)
        {
            if (graphic == null) return;
            var scale = graphic.rectTransform.localScale;
            scale.x = Mathf.Abs(scale.x) * (_mirrored ? -1f : 1f);
            graphic.rectTransform.localScale = scale;
        }

        /// <param name="first">Weapon slot 1.</param>
        /// <param name="second">Weapon slot 2.</param>
        public void SetWeapons(in WeaponSlotState first, in WeaponSlotState second)
        {
            if (first.Same(_melee.State) && second.Same(_ranged.State)) return;
            _melee.State = first;
            _ranged.State = second;
            Refresh();
        }

        /// <summary>The throwable: Icon, Ammo = count, Active = aiming.</summary>
        public void SetThrowable(in WeaponSlotState state)
        {
            if (state.Same(_throwState)) return;
            _throwState = state;
            Refresh();
        }

        public void SetUse(UseTarget target)
        {
            if (_useTarget == target) return;
            _useTarget = target;
            Refresh();
        }

        private void Refresh()
        {
            if (_style == null) return;
            PaintButton(_attack, true, false, _attackPress);
            PaintButton(_gas, true, false, _gasPress);
            PaintButton(_brake, true, false, _brakePress);
            PaintSlot(_melee);
            PaintSlot(_ranged);
            PaintUse();
            PaintThrow();
        }

        private void PaintThrow()
        {
            if (_throw == null) return;
            PaintButton(_throw, _editing || _throwState.Equipped, _throwState.Active, _throwPress);
            if (_throwIcon != null)
            {
                _throwIcon.sprite = _throwState.Icon != null ? _throwState.Icon : _throwIconFallback;
                var color = _throwState.Active ? _style.Accent : _style.Text;
                if (!_editing && !_throwState.Equipped) color.a *= _style.DisabledAlpha;
                _throwIcon.color = color;
            }

            if (_throwCount != null)
            {
                _throwCount.enabled = _throwState.Equipped;
                if (_throwState.Equipped && _shownThrowCount != _throwState.Ammo)
                {
                    _shownThrowCount = _throwState.Ammo;
                    _throwCount.SetText("×{0}", _throwState.Ammo);
                }
            }
        }

        private void PaintButton(UiShape shape, bool enabled, bool accent, TouchPress press, bool danger = false)
        {
            if (shape == null) return;
            var chamfered = shape.Kind == UiShapeKind.ChamferedRect;
            var line = danger ? _style.Danger : accent ? _style.Accent : chamfered ? ButtonLine : _style.Line;
            var fill = _style.Fill;
            if (chamfered)
            {
                fill = accent ? ActiveFill : ButtonFill;
                fill.a = Mathf.Max(_style.Fill.a, 0.65f);
                shape.StrokeWidth = accent || danger ? 3.5f : 2.5f;
            }
            if (press != null && press.IsPressed) fill = _style.PressedFill;
            if (!enabled)
            {
                line.a *= _style.DisabledAlpha;
                fill.a *= _style.DisabledAlpha;
            }

            shape.Stroke = line;
            shape.Fill = fill;
        }

        private void PaintSlot(SlotView slot)
        {
            var state = slot.State;
            PaintButton(slot.Shape, _editing || state.Equipped, state.Active, slot.Press, state.Equipped && state.OutOfAmmo);
            if (slot.Icon != null)
            {
                slot.Icon.enabled = _editing || state.Equipped;
                if (slot.Icon.enabled)
                {
                    slot.Icon.sprite = state.Icon != null ? state.Icon : slot.Fallback;
                    var color = _style.Text;
                    if (state.Reloading || state.OutOfAmmo) color.a *= 0.5f;
                    slot.Icon.color = color;
                }
            }

            PaintAmmo(slot);
            PaintReserve(slot);
        }

        private void PaintAmmo(SlotView slot)
        {
            var state = slot.State;
            var shown = state.Equipped && state.Magazine > 0;
            var reloading = state.Equipped && state.Reloading;
            var count = shown ? Mathf.Min(state.Magazine, MaxTicks) : 0;
            PlaceTicks(slot, count);

            // More rounds than ticks: each tick stands for a share of the magazine.
            var lit = shown && !reloading ? Mathf.CeilToInt(state.Ammo * count / (float)state.Magazine) : 0;
            var dim = state.OutOfAmmo ? _style.Danger : _style.Line;
            dim.a *= 0.3f;
            if (slot.Ticks != null)
                for (var i = 0; i < slot.Ticks.Length; i++)
                    if (slot.Ticks[i] != null)
                        slot.Ticks[i].Fill = i < lit ? _style.Text : dim;

            if (slot.Reload == null) return;
            var progress = Mathf.Clamp01(state.Reload);
            slot.Reload.enabled = reloading && progress > 0f;
            if (slot.Reload.enabled)
                slot.Reload.rectTransform.localScale = new Vector3(progress, 1f, 1f);
        }

        /// <summary>The reserve under the icon; hidden for melee and an endless reserve (the base pistol).</summary>
        private void PaintReserve(SlotView slot)
        {
            if (slot.Reserve == null) return;
            var state = slot.State;
            var shown = state.Equipped && state.Magazine > 0 && state.Reserve >= 0;
            slot.Reserve.enabled = shown;
            if (!shown) return;
            if (slot.ShownReserve != state.Reserve)
            {
                slot.ShownReserve = state.Reserve;
                slot.Reserve.SetText("{0}", state.Reserve);
            }

            slot.Reserve.color = state.Reserve == 0 ? _style.Danger : _style.MutedText;
        }

        /// <summary>Spreads the magazine ticks along the straight part of the outer top edge.</summary>
        private void PlaceTicks(SlotView slot, int count)
        {
            if (count == slot.PlacedTicks || slot.Ticks == null) return;
            slot.PlacedTicks = count;
            var halfWidth = slot.Shape.rectTransform.rect.width * 0.5f;
            var start = -halfWidth + slot.Shape.CornerRadius + TickEdgeInset;
            var end = halfWidth - TickEdgeInset;
            for (var i = 0; i < slot.Ticks.Length; i++)
            {
                var tick = slot.Ticks[i];
                if (tick == null) continue;
                var visible = i < count;
                tick.gameObject.SetActive(visible);
                if (!visible) continue;
                var rect = tick.rectTransform;
                var fraction = count > 1 ? i / (float)(count - 1) : 0.5f;
                rect.anchoredPosition = new Vector2(Mathf.Lerp(start, end, fraction), rect.anchoredPosition.y);
            }
        }

        private void PaintUse()
        {
            var available = _useTarget != UseTarget.None;
            PaintButton(_use, available, available, _usePress);
            if (_use != null && !available)
            {
                // Still a button (nothing happens): faint, not disabled-looking grey.
                var line = ButtonLine;
                line.a *= 0.55f;
                _use.Stroke = line;
            }

            if (_useIcon == null) return;
            if (_useTarget == UseTarget.PickUp && _pickUpIcon != null) _useIcon.sprite = _pickUpIcon;
            else if (_useTarget == UseTarget.Door && _doorIcon != null) _useIcon.sprite = _doorIcon;
            else if (_useTarget == UseTarget.Vehicle && _vehicleIcon != null) _useIcon.sprite = _vehicleIcon;
            var color = available ? _style.Accent : _style.Text;
            if (!available) color.a *= 0.45f;
            _useIcon.color = color;
        }
    }
}
