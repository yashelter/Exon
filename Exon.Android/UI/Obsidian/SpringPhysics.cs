using System;
using System.Collections.Generic;
using Android.Views;

namespace Exon.Android.UI.Obsidian;

/// <summary>
/// Ultra-lightweight Choreographer-synced damped spring engine.
/// - Runs strictly at display vsync ONLY while at least one spring is moving (0% CPU when idle).
/// - 100% interruptible: grabbing a view mid-animation immediately stops the spring and hands 1:1 control to touch.
/// - Preserves exact pointer release velocity for natural momentum and partial-swipe cancellation.
/// </summary>
public sealed class SpringDriver : Java.Lang.Object, Choreographer.IFrameCallback
{
    private readonly List<SpringFloat> _active = new(8);
    private bool _running;
    private long _lastFrameNanos;

    public SpringFloat Create(float initial = 0f, float stiffness = 320f, float damping = 28f, Action<float>? onChanged = null)
    {
        return new SpringFloat(this, initial, stiffness, damping, onChanged);
    }

    internal void Register(SpringFloat spring)
    {
        if (!_active.Contains(spring))
            _active.Add(spring);

        if (!_running)
        {
            _running = true;
            _lastFrameNanos = 0;
            Choreographer.Instance?.PostFrameCallback(this);
        }
    }

    public void StopAll()
    {
        _active.Clear();
        _running = false;
        try { Choreographer.Instance?.RemoveFrameCallback(this); } catch { }
    }

    public void DoFrame(long frameTimeNanos)
    {
        if (!_running)
            return;

        float dt = _lastFrameNanos == 0
            ? 0.016f
            : Math.Clamp((frameTimeNanos - _lastFrameNanos) / 1_000_000_000f, 0.004f, 0.032f);
        _lastFrameNanos = frameTimeNanos;

        for (int i = _active.Count - 1; i >= 0; i--)
        {
            var s = _active[i];
            if (!s.Step(dt))
            {
                _active.RemoveAt(i);
            }
        }

        if (_active.Count > 0)
        {
            Choreographer.Instance?.PostFrameCallback(this);
        }
        else
        {
            _running = false;
        }
    }
}

public sealed class SpringFloat
{
    private readonly SpringDriver _driver;
    private Action? _onSettled;
    private bool _isActive;

    public float Value { get; private set; }
    public float Target { get; private set; }
    public float Velocity { get; private set; }
    public float Stiffness { get; set; }
    public float Damping { get; set; }
    public bool IsDragging { get; private set; }
    public Action<float>? OnChanged { get; set; }

    internal SpringFloat(SpringDriver driver, float initial, float stiffness, float damping, Action<float>? onChanged)
    {
        _driver = driver;
        Value = initial;
        Target = initial;
        Stiffness = stiffness;
        Damping = damping;
        OnChanged = onChanged;
    }

    public void SetImmediate(float value)
    {
        _isActive = false;
        IsDragging = false;
        Value = value;
        Target = value;
        Velocity = 0f;
        _onSettled = null;
        OnChanged?.Invoke(Value);
    }

    public void BeginDrag()
    {
        _isActive = false;
        IsDragging = true;
        Velocity = 0f;
        _onSettled = null;
    }

    public void DragTo(float value)
    {
        _isActive = false;
        IsDragging = true;
        Value = value;
        Target = value;
        Velocity = 0f;
        OnChanged?.Invoke(Value);
    }

    public void AnimateTo(float target, float initialVelocity = 0f, Action? onSettled = null)
    {
        IsDragging = false;
        _isActive = true;
        Target = target;
        if (MathF.Abs(initialVelocity) > 0.0001f)
            Velocity = initialVelocity;
        _onSettled = onSettled;
        _driver.Register(this);
    }

    internal bool Step(float dt)
    {
        if (IsDragging || !_isActive)
        {
            _isActive = false;
            return false;
        }

        const float maxSubStep = 1f / 240f;
        float remaining = dt;
        while (remaining > 0f)
        {
            float h = MathF.Min(remaining, maxSubStep);
            float force = -Stiffness * (Value - Target);
            float damper = -Damping * Velocity;
            Velocity += (force + damper) * h;
            Value += Velocity * h;
            remaining -= h;
        }

        if (MathF.Abs(Value - Target) < 0.0008f && MathF.Abs(Velocity) < 0.004f)
        {
            Value = Target;
            Velocity = 0f;
            _isActive = false;
            OnChanged?.Invoke(Value);
            var cb = _onSettled;
            _onSettled = null;
            cb?.Invoke();
            return _isActive;
        }

        OnChanged?.Invoke(Value);
        return _isActive;
    }
}
