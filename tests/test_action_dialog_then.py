"""Source contracts for the Windows-only same-dialog sequence (live C5 covers dispatch)."""
from pathlib import Path

ROOT = Path(__file__).parents[1]
SOURCE = ROOT / 'native/managed-plugin/src/Etch.Plugin/ActionDialogPolicy.cs'
TEXT = SOURCE.read_text()
THEN = TEXT.split('private async Task<string?> PressThen(', 1)[1].split('private async Task FailThen(', 1)[0]
CANCEL = TEXT.split('private async Task FailThen(', 1)[1].split('private async Task<string?> PressAfterChild(', 1)[0]


def test_then_requires_named_check_and_excludes_after_child_and_menu():
    assert 'ThenControl? Then = null' in TEXT
    assert 'value.AfterChild is not null || then.Verify is null || string.IsNullOrWhiteSpace(then.Verify.Name)' in TEXT
    assert 'value.Then?.Activation == ControlActivation.MenuItemMouse' in TEXT
    assert 'value.Then?.ControlText' in TEXT.split('// Every alias')[0]


def test_then_does_not_extend_expectation_or_monitor_acknowledgement():
    expectation = TEXT.split('schema = "org.etch.action-dialog-expectation"')[1].split('// Ignore only windows')[0]
    assert 'version = "3.0.0"' in expectation
    assert 'then =' not in expectation.lower()
    assert 'WaitForDelegation' not in THEN and 'DialogPolicyMonitor' not in THEN


def test_primary_activation_precedes_then_and_remains_exact_route():
    body = TEXT.split('var primaryActivatedUtc =')[1].split('// A hidden window')[0]
    assert body.index('Activate(window, control, allowed.Activation)') < body.index('PressThen(')
    assert body.index('!activation.Delivered') < body.index('PressThen(')
    assert body.index('PressThen(') < body.index('PressAfterChild(')
    assert THEN.count('Activate(window, target, declared.Activation)') == 1
    assert 'BmClick' not in THEN and 'PostMessage' not in THEN


def test_closed_primary_or_child_never_runs_check_or_then():
    assert THEN.index('if (!Open() || ChildObserved())') < THEN.index('declared.Verify.Run(window)')
    assert 'childModalOpened || ModalChildOpen(window) || Events.Any' in THEN
    assert 'value.ObservedUtc >= primaryActivatedUtc && value.WindowHandle != window.ToInt64()' in THEN
    assert 'Primary closed the dialog or opened a child.' in THEN


def test_structure_lease_and_pid_match_are_checked_before_verify_and_press():
    assert 'StructureMatches(allowed, content) && Match(window, content, allowed) is not null' in THEN
    assert THEN.index('if (!Same(content))') < THEN.index('declared.Verify.Run(window)')
    assert THEN.index('ChildObserved() || !Same(content) || NamedControl(') < THEN.index('Activate(window, target')
    assert THEN.count('content = CaptureFingerprint(window)') == 2


def test_deny_list_checked_before_verify_and_follow_up():
    assert THEN.count('if (Denied(content.ClassName + "\\n" + content.Title))') == 2
    assert THEN.count('await CancelDenied(') == 2
    assert THEN.index('if (Denied(') < THEN.index('declared.Verify.Run(window)')
    assert THEN.rindex('if (Denied(') < THEN.index('Activate(window, target')


def test_check_exception_or_closed_during_check_never_activates_then():
    assert 'catch (Exception error)' in THEN
    assert 'declared.Verify!.Name + ":" + error.Message' in THEN
    assert 'Dialog closed during verification.' in THEN
    assert THEN.index('Dialog closed during verification.') < THEN.index('Activate(window, target')


def test_identity_changed_control_missing_ambiguous_disabled_and_child_fail_closed():
    assert 'NamedControl(window, content, declared.ControlClass, declared.ControlText, declared.Activation) is not { Enabled: true } target' in THEN
    assert 'Follow-up identity, child or control check failed.' in THEN
    assert 'Failure is null' in THEN
    assert 'Post-primary structural identity changed.' in THEN


def test_rejected_then_and_nonclosing_then_cleanup_with_correct_failure():
    assert 'if (!activation.Delivered)' in THEN
    assert 'Follow-up activation rejected: ' in THEN
    assert 'DateTimeOffset.UtcNow.AddSeconds(10)' in THEN
    assert '"ACTION_DIALOG_REMAINED_OPEN", declared.ControlText' in THEN
    assert THEN.index('if (Open())') < THEN.index('Enqueue(new("handled"')
    assert '"THEN_" + verified + ";" + activation.Route' in THEN


def test_failure_cancel_is_declared_same_structure_enabled_unambiguous():
    assert 'AllowList.Where(value => value.ControlText == "Cancel" && StructureMatches(value, content) && Match(window, content, value) is not null)' in CANCEL
    assert '!ModalChildOpen(window) && cancels.Length == 1' in CANCEL
    assert 'cancel.Prepare.Run(window)' in CANCEL
    assert 'NamedControl(window, content, cancel.ControlClass, cancel.ControlText, cancel.Activation) is { Enabled: true } target' in CANCEL
    assert CANCEL.count('Activate(window, target, cancel.Activation)') == 1
    assert 'catch (Exception error)' in CANCEL
    assert 'Abandon(window, new ApiException(422, code, reason))' in CANCEL


def test_failure_cancel_reaudits_deny_and_modal_child_after_preparation():
    prepare = CANCEL.index('cancel.Prepare.Run(window)')
    press = CANCEL.index('Activate(window, target')
    assert prepare < CANCEL.rindex('content = CaptureFingerprint(window)') < press
    assert prepare < CANCEL.rindex('if (Denied(') < press
    assert prepare < CANCEL.rindex('!ModalChildOpen(window)') < press
    assert CANCEL.count('await CancelDenied(') == 2


def test_then_primary_latches_modal_child_before_invoke_returns():
    observe = TEXT.split('ActivateThenPrimary(nint window', 1)[1].split('private async Task<string?> PressThen(', 1)[0]
    assert 'ModalChildOpen(window)' in observe
    assert 'Interlocked.Exchange(ref observedChild, 1)' in observe
    assert observe.index('await ready.Task') < observe.index('await Activate(')
    assert 'activation.ChildModalOpened || Volatile.Read(ref observedChild) != 0' in observe
    assert 'finally { observationStop.Cancel(); await observer.ConfigureAwait(false); }' in observe


def test_stale_capture_and_uia_failure_close_and_fail_without_retrying_then():
    assert 'catch (Exception error)' in THEN.split('PressThenCore(nint window')[0]
    assert 'Follow-up capture failed: ' in THEN
    assert 'Cancel capture failed: ' in CANCEL
    assert CANCEL.rindex('catch (Exception error)') < CANCEL.index('Abandon(window, new ApiException(422, code, reason))')


def test_failure_cleanup_never_closes_a_reused_foreign_window():
    assert CANCEL.index('GetWindowThreadProcessId(window, out var process)') < CANCEL.index('CaptureFingerprint(window)')
    assert 'if (process != Environment.ProcessId)' in CANCEL
    assert 'Window no longer belongs to this process.' in CANCEL
    assert CANCEL.index('return;') < CANCEL.index('CaptureFingerprint(window)')
