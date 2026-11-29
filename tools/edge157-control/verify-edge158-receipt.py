"""Isolated strict Chrome 157 experiment gate. Never the qualified Chrome 158 or WebView2 gate."""
import argparse
import copy
import json
import pathlib
import re

CONSTANTS = {
    "schema": "suprachat-full-edge158-userscript-control/v1",
    "evidence": "DISPOSABLE_FULL_EDGE158_AND_LOOPBACK_ONLY",
    "browser": "MICROSOFT_EDGE",
    "protocol": "W3C_WEBDRIVER_LOCAL_MSEDGEDRIVER_PIPE_TO_EDGE",
    "client_version": "Selenium.WebDriver/4.54.0",
    "selector_baseline": "EDGE_158_EXPERIMENTAL_PUBLIC_CONTROLS",
    "extension_version": "2.50.0",
    "extension_archive_sha256": "72f1de5a2edc4bc3cd3b3ca06c2b3631cdde4f06f8ed9e8b2b565bf77258b36c",
}
REQUIRED = """completion_observed archive_verified package_unchanged_after_run fresh_profile_observed
launch_arguments_audited developer_mode_control_observed developer_mode_enabled load_unpacked_control_observed
native_folder_dialog_observed native_folder_field_observed native_folder_selected extension_inventory_verified
allow_user_scripts_control_observed allow_user_scripts_enabled extension_reload_control_observed
reload_success_toast_initially_absent reload_success_toast_observed extension_context_reloaded
dashboard_observed canary_created_through_upstream_ui first_navigation_observed first_marker_sampled first_marker_present
gm_storage_readback gm_persistence_observed nonmatching_route_excluded disabled_script_excluded reenabled_script_observed
script_deleted_through_upstream_ui deleted_script_excluded browser_process_observed process_ownership_reliable
browser_processes_exited driver_process_exited owned_files_removed""".split()
FALSE_SCOPE = """owner_profile_used authenticated_provider_used model_invoked extension_patched internal_permission_mutation
raw_payload_exported webview2_qualified host_only_cause_established mcp_qualified production_admitted""".split()
CODES = ["failure_code", "cleanup_failure_code", "native_picker_diagnostic_code", "first_marker_diagnostic_code"]
PHASES = """startup verify-owned-inputs start-owned-chromedriver audit-actual-browser-launch observe-developer-mode-control
load-unpacked-through-native-picker click-load-unpacked-control await-native-folder-selection
observe-installed-extension observe-api-before-permission enable-user-scripts-through-control
reload-owned-extension-through-control save-canary-through-upstream-editor observe-first-gm-canary observe-gm-persistence
observe-nonmatching-route disable-owned-canary reenable-owned-canary delete-owned-canary close-owned-browser verified""".split()
COUNTERS = """accepted_clients completed_requests fixture_documents_served rejected_at_capacity request_deadline_expirations
header_limit_rejections invalid_request_rejections active_clients peak_active_clients""".split()
API_FLAGS = ["sampled", "method_available", "method_completed", "method_succeeded"]
DOCUMENT_FLAGS = ["sampled", "expected_url_matches", "owned_runtime_matches", "i18n_available", "dashboard_marker_present"]
DOCUMENT_ERRORS = {None, "POST_RELOAD_DIAGNOSTIC_CANCELLED", "POST_RELOAD_DOCUMENT_DIAGNOSTIC_FAILED",
                   "POST_RELOAD_CONTEXT_CHANGED", "POST_RELOAD_API_DIAGNOSTIC_FAILED"}


def require(value, code):
    if not value:
        raise ValueError(code)


def validate(receipt, require_pass=False):
    expected = set(CONSTANTS) | set(REQUIRED) | set(FALSE_SCOPE) | set(CODES) | {
        "passed", "forced_process_cleanup_used", "browser_version", "driver_version", "phase", "classification", "failure_phase",
        "allow_user_scripts_initially_enabled", "api_before_permission", "api_after_permission", "after_reload_document", "loopback_fixture"}
    require(type(receipt) is dict and set(receipt) == expected, "RECEIPT_FIELDS_INVALID")
    require(all(receipt[key] == value for key, value in CONSTANTS.items()), "RECEIPT_IDENTITY_INVALID")
    require(all(type(receipt[key]) is bool for key in REQUIRED + FALSE_SCOPE + ["passed", "forced_process_cleanup_used"]), "BOOLEAN_INVALID")
    require(all(receipt[key] is False for key in FALSE_SCOPE), "SCOPE_ESCALATION_REFUSED")
    require(receipt["allow_user_scripts_initially_enabled"] is None or type(receipt["allow_user_scripts_initially_enabled"]) is bool,
            "INITIAL_PERMISSION_INVALID")
    require(receipt["phase"] in PHASES and (receipt["failure_phase"] is None or receipt["failure_phase"] in PHASES), "PHASE_INVALID")
    require(receipt["classification"] in {"UNQUALIFIED", "FAILED_OR_ENVIRONMENT_UNQUALIFIED", "QUALIFIED_DISPOSABLE_FULL_EDGE158_CANARY"}, "CLASSIFICATION_INVALID")
    for key in CODES:
        value = receipt[key]
        require(value is None or type(value) is str and re.fullmatch(r"[A-Z][A-Z0-9_]{1,63}", value), "DIAGNOSTIC_INVALID")
    for key in ["browser_version", "driver_version"]:
        value = receipt[key]
        require(type(value) is str and len(value) <= 64 and (value == "unobserved" or re.fullmatch(r"\d+\.\d+\.\d+\.\d+", value)), "VERSION_INVALID")
    document = receipt["after_reload_document"]
    require(type(document) is dict and set(document) == set(DOCUMENT_FLAGS) | {"ready_state", "diagnostic_error_code"}, "DOCUMENT_FIELDS_INVALID")
    require(all(type(document[key]) is bool for key in DOCUMENT_FLAGS), "DOCUMENT_BOOLEAN_INVALID")
    require(document["ready_state"] in {"unobserved", "loading", "interactive", "complete", "other"}, "DOCUMENT_READY_STATE_INVALID")
    require(document["diagnostic_error_code"] in DOCUMENT_ERRORS, "DOCUMENT_DIAGNOSTIC_INVALID")
    if document["sampled"]:
        require(document["ready_state"] != "unobserved", "DOCUMENT_SAMPLE_UNOBSERVED")
    else:
        require(document["ready_state"] == "unobserved" and not any(document[key] for key in DOCUMENT_FLAGS), "DOCUMENT_UNSAMPLED_CLAIMS")
    for key in ["api_before_permission", "api_after_permission"]:
        api = receipt[key]
        require(type(api) is dict and set(api) == set(API_FLAGS) | {"namespace_type", "bootstrap_registration_count", "error_kind"}, "API_FIELDS_INVALID")
        require(all(type(api[name]) is bool for name in API_FLAGS), "API_BOOLEAN_INVALID")
        require(api["namespace_type"] in {"unobserved", "undefined", "object", "function", "other"}, "API_NAMESPACE_INVALID")
        require(api["error_kind"] in {"none", "Error", "TypeError", "ReferenceError", "DOMException", "SecurityError", "NotSupportedError", "Other", "InvalidResponse", "ContextUnverified"}, "API_ERROR_INVALID")
        count = api["bootstrap_registration_count"]
        require(count is None or type(count) is int and 0 <= count <= 16, "API_COUNT_INVALID")
        if not api["sampled"]:
            require(not any(api[name] for name in API_FLAGS) and api["namespace_type"] == "unobserved" and count is None,
                    "API_UNSAMPLED_CLAIMS")
        if api["method_succeeded"]:
            require(all(api[name] for name in API_FLAGS) and count is not None and api["error_kind"] == "none", "API_COMPLETION_INVALID")
        if api["error_kind"] == "ContextUnverified":
            require(key == "api_after_permission" and not any(api[name] for name in API_FLAGS) and
                    api["namespace_type"] == "unobserved" and count is None, "API_UNOWNED_CONTEXT_CLAIMS")
        if key == "api_after_permission" and api["sampled"]:
            require(document["sampled"] and document["expected_url_matches"] and document["owned_runtime_matches"], "API_CONTEXT_UNVERIFIED")
    fixture = receipt["loopback_fixture"]
    require(type(fixture) is dict and set(fixture) == set(COUNTERS) | {"accept_loop_stopped", "owned_clients_drained"}, "FIXTURE_FIELDS_INVALID")
    require(all(type(fixture[key]) is int and 0 <= fixture[key] <= 1000 for key in COUNTERS), "FIXTURE_COUNTER_INVALID")
    require(all(type(fixture[key]) is bool for key in ["accept_loop_stopped", "owned_clients_drained"]), "FIXTURE_BOOLEAN_INVALID")
    if receipt["passed"]:
        before = receipt["api_before_permission"]
        after = receipt["api_after_permission"]
        # This experimental lane claims a real ordinary permission transition,
        # not merely that scripts worked at some point in an arbitrary profile.
        require(receipt["allow_user_scripts_initially_enabled"] is False,
                "FRESH_PERMISSION_BASELINE_INVALID")
        require(before["sampled"] is True and before["namespace_type"] == "undefined" and
                before["method_available"] is False and before["method_completed"] is False and
                before["method_succeeded"] is False and before["bootstrap_registration_count"] is None and
                before["error_kind"] == "none", "BEFORE_PERMISSION_API_NOT_ABSENT")
        require(after["sampled"] is True and after["namespace_type"] == "object" and
                after["method_available"] is True and after["method_completed"] is True and
                after["method_succeeded"] is True and
                after["bootstrap_registration_count"] is not None and
                1 <= after["bootstrap_registration_count"] <= 16 and after["error_kind"] == "none",
                "AFTER_PERMISSION_API_NOT_WORKING")
        require(receipt["phase"] == "verified" and receipt["classification"] == "QUALIFIED_DISPOSABLE_FULL_EDGE158_CANARY", "PASS_STATE_INVALID")
        require(all(receipt[key] for key in REQUIRED) and all(receipt[key] is None for key in CODES) and receipt["failure_phase"] is None,
                "PASS_WITH_MISSING_EVIDENCE")
        require(not receipt["forced_process_cleanup_used"], "PASS_AFTER_FORCED_CLEANUP_REFUSED")
        require(receipt["allow_user_scripts_initially_enabled"] is not None and receipt["api_after_permission"]["method_succeeded"], "PERMISSION_UNQUALIFIED")
        require(all(document[key] for key in DOCUMENT_FLAGS) and document["diagnostic_error_code"] is None,
                "PASS_WITH_DOCUMENT_DIAGNOSTIC_FAILURE")
        require(receipt["browser_version"].startswith("158.") and receipt["browser_version"].split(".")[:3] == receipt["driver_version"].split(".")[:3], "RUNTIME_PAIR_UNQUALIFIED")
        require(fixture["accept_loop_stopped"] and fixture["owned_clients_drained"] and fixture["active_clients"] == 0 and
                1 <= fixture["peak_active_clients"] <= 8 and fixture["fixture_documents_served"] >= 6, "FIXTURE_CLEANUP_OR_EXECUTION_UNQUALIFIED")
    elif require_pass:
        raise ValueError("FULL_CHROME_CONTROL_FAILED_OR_INCOMPLETE")


def validate_host(host):
    expected = {
        "schema": "suprachat-full-edge158-control-host/v1",
        "outcome": "CHILD_COMPLETED",
        "child_exit_observed": True,
        "child_exit_code": 0,
        "forced_termination": False,
        "child_receipt_present": True,
        "cleanup_inferred_from_host_exit": False,
        "production_admitted": False,
    }
    require(type(host) is dict and set(host) == set(expected), "HOST_FIELDS_INVALID")
    for key, value in expected.items():
        require(type(host[key]) is type(value) and host[key] == value, "HOST_EVIDENCE_INCOMPLETE")


def self_test():
    api = {**dict.fromkeys(API_FLAGS, True), "namespace_type": "object", "bootstrap_registration_count": 1, "error_kind": "none"}
    good = {**CONSTANTS, **dict.fromkeys(REQUIRED, True), **dict.fromkeys(FALSE_SCOPE, False), **dict.fromkeys(CODES, None),
            "passed": True, "forced_process_cleanup_used": False, "browser_version": "158.0.4370.33", "driver_version": "158.0.4370.33", "phase": "verified",
            "classification": "QUALIFIED_DISPOSABLE_FULL_EDGE158_CANARY", "failure_phase": None,
            "allow_user_scripts_initially_enabled": False, "api_before_permission": copy.deepcopy(api), "api_after_permission": copy.deepcopy(api),
            "after_reload_document": {**dict.fromkeys(DOCUMENT_FLAGS, True), "ready_state": "complete", "diagnostic_error_code": None},
            "loopback_fixture": {**dict.fromkeys(COUNTERS, 0), "accepted_clients": 12, "completed_requests": 12,
                                  "fixture_documents_served": 6, "peak_active_clients": 2, "accept_loop_stopped": True, "owned_clients_drained": True}}
    good["api_before_permission"] = {"sampled": True, "namespace_type": "undefined",
                                      "method_available": False, "method_completed": False,
                                      "method_succeeded": False, "bootstrap_registration_count": None, "error_kind": "none"}
    validate(good, True)
    good_host = {
        "schema": "suprachat-full-edge158-control-host/v1",
        "outcome": "CHILD_COMPLETED",
        "child_exit_observed": True,
        "child_exit_code": 0,
        "forced_termination": False,
        "child_receipt_present": True,
        "cleanup_inferred_from_host_exit": False,
        "production_admitted": False,
    }
    validate_host(good_host)
    rejected = 0
    for key in REQUIRED + FALSE_SCOPE + ["passed"]:
        bad = copy.deepcopy(good)
        bad[key] = not bad[key]
        try:
            validate(bad, True)
        except ValueError:
            rejected += 1
        else:
            raise ValueError("VALIDATOR_NEGATIVE_CASE_ACCEPTED")
    for mutate in [lambda r: r.update(failure_code="REAL_FIRST_FAILURE"),
                   lambda r: r.update(forced_process_cleanup_used=True),
                   lambda r: r["loopback_fixture"].update(active_clients=1),
                   lambda r: r["loopback_fixture"].update(accept_loop_stopped=False),
                   lambda r: r["loopback_fixture"].update(fixture_documents_served=1),
                   lambda r: r["api_after_permission"].update(method_succeeded=False),
                   lambda r: r.pop("after_reload_document"),
                   lambda r: r["after_reload_document"].update(sampled=False),
                   lambda r: r["after_reload_document"].update(expected_url_matches=False),
                   lambda r: r["after_reload_document"].update(owned_runtime_matches=False),
                   lambda r: r["after_reload_document"].update(i18n_available=False),
                   lambda r: r["after_reload_document"].update(dashboard_marker_present=False),
                   lambda r: r["after_reload_document"].update(ready_state="unobserved"),
                   lambda r: r["after_reload_document"].update(ready_state="raw document state"),
                   lambda r: r["after_reload_document"].update(i18n_available=1),
                   lambda r: r["after_reload_document"].update(extra="raw document content"),
                   lambda r: r["after_reload_document"].update(diagnostic_error_code="POST_RELOAD_API_DIAGNOSTIC_FAILED"),
                   lambda r: r["after_reload_document"].update(diagnostic_error_code="raw exception message"),
                   lambda r: r["api_after_permission"].update(error_kind="ContextUnverified"),
                   lambda r: r.update(browser_version="159.0.0.1"),
                   lambda r: r.update(extra="raw unexpected data"),
                   lambda r: r.update(evidence="DISPOSABLE_FULL_CHROME_AND_LOOPBACK_ONLY"),
                   lambda r: r.update(selector_baseline="CHROME_158_PUBLIC_EXTENSION_CONTROLS"),
                   lambda r: r.update(browser_version="157.0.4341.60"),
                   lambda r: r.update(browser_version="158.0.8127.89"),
                   lambda r: r.update(driver_version="158.0.8127.88"),
                   lambda r: r.update(allow_user_scripts_initially_enabled=True),
                   lambda r: r["api_before_permission"].update(namespace_type="object"),
                   lambda r: r["api_before_permission"].update(method_available=True),
                   lambda r: r["api_before_permission"].update(sampled=False),
                   lambda r: r["api_after_permission"].update(bootstrap_registration_count=0)]:
        bad = copy.deepcopy(good)
        mutate(bad)
        try:
            validate(bad, True)
        except ValueError:
            rejected += 1
        else:
            raise ValueError("VALIDATOR_NEGATIVE_CASE_ACCEPTED")
    # API availability after a failed UI gate remains diagnostic evidence only.
    failed_ui = copy.deepcopy(good)
    failed_ui.update(passed=False, phase="close-owned-browser", classification="FAILED_OR_ENVIRONMENT_UNQUALIFIED",
                     failure_phase="reload-owned-extension-through-control", failure_code="UPSTREAM_DASHBOARD_UNAVAILABLE",
                     extension_context_reloaded=False, canary_created_through_upstream_ui=False)
    failed_ui["after_reload_document"]["dashboard_marker_present"] = False
    validate(failed_ui)
    try:
        validate(failed_ui, True)
    except ValueError:
        rejected += 1
    else:
        raise ValueError("DIAGNOSTIC_API_ADMITTED_FAILED_UI")
    unsampled_failure = copy.deepcopy(failed_ui)
    unsampled_failure["api_after_permission"] = {
        **dict.fromkeys(API_FLAGS, False), "namespace_type": "unobserved",
        "bootstrap_registration_count": None, "error_kind": "TypeError"}
    unsampled_failure["after_reload_document"]["diagnostic_error_code"] = "POST_RELOAD_API_DIAGNOSTIC_FAILED"
    validate(unsampled_failure)
    for key, value in [("namespace_type", "object"), ("method_available", True),
                       ("method_completed", True), ("bootstrap_registration_count", 0)]:
        bad = copy.deepcopy(unsampled_failure)
        bad["api_after_permission"][key] = value
        try:
            validate(bad)
        except ValueError:
            rejected += 1
        else:
            raise ValueError("UNSAMPLED_API_EVIDENCE_ACCEPTED")
    for key, invalid in [("schema", "suprachat-full-chrome-control-host/v1"),
                         ("outcome", "CHILD_FAILED"), ("child_exit_observed", False),
                         ("child_exit_code", 1), ("child_exit_code", False),
                         ("forced_termination", True), ("child_receipt_present", False),
                         ("cleanup_inferred_from_host_exit", True), ("production_admitted", True)]:
        bad = copy.deepcopy(good_host)
        bad[key] = invalid
        try:
            validate_host(bad)
        except ValueError:
            rejected += 1
        else:
            raise ValueError("HOST_EVIDENCE_ACCEPTED")
    print(json.dumps({"schema": "suprachat-edge158-experimental-validator-checks/v1", "passed": True, "rejected_counterexamples": rejected,
                      "native_browser_executed": False, "production_admitted": False}))


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("receipt", nargs="?")
    parser.add_argument("--require-pass", action="store_true")
    parser.add_argument("--host")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    try:
        if args.self_test:
            self_test()
        else:
            require(args.receipt is not None, "RECEIPT_REQUIRED")
            payload = pathlib.Path(args.receipt).read_bytes()
            require(len(payload) <= 16384, "RECEIPT_SIZE_LIMIT")
            document = json.loads(payload.decode("utf-8-sig"))
            validate(document, args.require_pass)
            if args.require_pass:
                require(args.host is not None, "HOST_RECEIPT_REQUIRED")
                host_bytes = pathlib.Path(args.host).read_bytes()
                require(len(host_bytes) <= 4096, "HOST_RECEIPT_SIZE_LIMIT")
                validate_host(json.loads(host_bytes.decode("utf-8-sig")))
            print(json.dumps({"schema": "suprachat-edge158-experimental-validation/v1", "passed": document["passed"],
                              "phase": document["phase"], "failure_code": document["failure_code"], "production_admitted": False}))
    except (ValueError, OSError, TypeError, KeyError):
        print(json.dumps({"schema": "suprachat-edge158-experimental-validation/v1", "passed": False,
                          "reason": "RECEIPT_INVALID_FAILED_OR_INCOMPLETE", "production_admitted": False}))
        raise SystemExit(1)
