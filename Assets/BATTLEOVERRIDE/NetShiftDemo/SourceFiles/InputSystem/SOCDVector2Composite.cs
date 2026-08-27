using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Layouts;
using UnityEngine.InputSystem.Utilities;
#if UNITY_EDITOR
using UnityEditor;
#endif

#if UNITY_EDITOR
[InitializeOnLoad]
#endif
[DisplayStringFormat("{forward}/{left}/{back}/{right}")]
public class SOCDVector2Composite : InputBindingComposite<Vector2>
{
    [InputControl(layout = "Button")] public int forward = 0;
    [InputControl(layout = "Button")] public int back = 0;
    [InputControl(layout = "Button")] public int left = 0;
    [InputControl(layout = "Button")] public int right = 0;

    [Tooltip("If true, orthogonal vectors are normalized to length 1 (e.g. diagonal movement speed is the same as cardinal).")]
    public bool normalize = true;

    private long _lastXTime = 0;
    private long _lastYTime = 0;

    private bool _prevForward;
    private bool _prevBack;
    private bool _prevLeft;
    private bool _prevRight;

    static SOCDVector2Composite()
    {
        InputSystem.RegisterBindingComposite<SOCDVector2Composite>("SOCDVector2");
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Init() { }

    public override Vector2 ReadValue(ref InputBindingCompositeContext context)
    {
        bool upBtn = context.ReadValueAsButton(forward);
        bool downBtn = context.ReadValueAsButton(back);
        bool leftBtn = context.ReadValueAsButton(left);
        bool rightBtn = context.ReadValueAsButton(right);

        long t = System.Diagnostics.Stopwatch.GetTimestamp();
        // Prevent exactly 0 to avoid ambiguity
        if (t == 0) t = 1;

        if (upBtn && !_prevForward) _lastYTime = t;
        if (downBtn && !_prevBack) _lastYTime = -t;
        if (rightBtn && !_prevRight) _lastXTime = t;
        if (leftBtn && !_prevLeft) _lastXTime = -t;

        _prevForward = upBtn;
        _prevBack = downBtn;
        _prevLeft = leftBtn;
        _prevRight = rightBtn;

        float y = 0f;
        if (upBtn && downBtn) y = _lastYTime > 0 ? 1f : -1f;
        else if (upBtn) y = 1f;
        else if (downBtn) y = -1f;

        float x = 0f;
        if (leftBtn && rightBtn) x = _lastXTime > 0 ? 1f : -1f;
        else if (rightBtn) x = 1f;
        else if (leftBtn) x = -1f;

        Vector2 result = new Vector2(x, y);
        if (normalize && result.sqrMagnitude > 1f)
        {
            result.Normalize();
        }

        return result;
    }

    public override float EvaluateMagnitude(ref InputBindingCompositeContext context)
    {
        return ReadValue(ref context).magnitude;
    }
}
