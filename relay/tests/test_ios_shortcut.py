"""Tests for scripts/generate-ios-shortcut.py plist structure and regex extraction."""

from __future__ import annotations

import importlib.util
import re
from pathlib import Path

import pytest

_REPO_ROOT = Path(__file__).resolve().parents[2]
_SCRIPT_PATH = _REPO_ROOT / "scripts" / "generate-ios-shortcut.py"
_SIGNED_SHORTCUT_PATH = _REPO_ROOT / "relay" / "ios" / "Forward-OTP.shortcut"
_SIGNED_COPIED_SHORTCUT_PATH = _REPO_ROOT / "relay" / "ios" / "Forward-Copied-OTP.shortcut"


def _load_generator():
    spec = importlib.util.spec_from_file_location("generate_ios_shortcut", _SCRIPT_PATH)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _simulate_shortcut_extract(module, sms_text: str) -> str | None:
    cleaned = re.sub(module.CURRENCY_STRIP_PATTERN, " ", sms_text, flags=re.IGNORECASE)
    match = re.search(module.CODE_MATCH_PATTERN, cleaned)
    return match.group(0) if match else None


def test_build_shortcut_plist_structure() -> None:
    mod = _load_generator()
    plist = mod.build_shortcut_plist()
    actions = plist["WFWorkflowActions"]
    assert actions[0]["WFWorkflowActionIdentifier"] == "is.workflow.actions.gettext"
    assert actions[1]["WFWorkflowActionIdentifier"] == "is.workflow.actions.gettext"
    assert actions[2]["WFWorkflowActionIdentifier"] == "is.workflow.actions.text.replace"
    assert actions[3]["WFWorkflowActionIdentifier"] == "is.workflow.actions.text.match"
    assert actions[3]["WFWorkflowActionParameters"]["WFMatchTextPattern"] == mod.CODE_MATCH_PATTERN
    assert [q["ActionIndex"] for q in plist["WFWorkflowImportQuestions"]] == [0, 1]


@pytest.mark.parametrize("path", [_SIGNED_SHORTCUT_PATH, _SIGNED_COPIED_SHORTCUT_PATH])
def test_signed_shortcut_has_aea1_header(path: Path) -> None:
    assert path.read_bytes()[:4] == b"AEA1"


@pytest.mark.parametrize(
    ("sms_text", "expected"),
    [
        ("Banco - Consulta de Movimentos e Extratos - Codigo Autorizacao: 4829103", "4829103"),
        ("Banco - Transferencia EUR 1250.00 - Codigo Autorizacao: 7104829", "7104829"),
        ("Seu código de autorização para EUR 1500 é 820194.", "820194"),
        ("HSBC: Your verification code for HKD 1,250.00 at AMAZON is 849201.", "849201"),
        ("HSBC: Use OTP 482910 to approve HKD 1250 at Apple Store.", "482910"),
        ("DKB: Ihre mTAN für die Überweisung über EUR 1250 lautet 492018.", "492018"),
        ("【阿里云】您的验证码为849201，5分钟内有效，请勿泄露。", "849201"),
        ("恒生銀行：一次性密碼 510293 用於確認 880 HKD 交易。", "510293"),
        ("【招商银行】您正在进行支付，动态码662819，金额1500元。", "662819"),
        ("Date 2026-12-07 14:30 verification code: 619284", "619284"),
        ("Invalid gesture 0xc000006d, retry code 529184", "529184"),
        ("Your verification code is 123456789.", None),
    ],
)
def test_shortcut_extracts_otp_after_currency_strip(sms_text: str, expected: str | None) -> None:
    mod = _load_generator()
    assert _simulate_shortcut_extract(mod, sms_text) == expected


def _simulate_copied_extract(module, clipboard: str) -> str | None:
    cleaned = re.sub(module.COPIED_STRIP_PATTERN, "", clipboard)
    match = re.search(module.COPIED_MATCH_PATTERN, cleaned)
    return match.group(0) if match else None


def _json_items(action: dict) -> dict[str, object]:
    items = action["WFWorkflowActionParameters"]["WFJSONValues"]["Value"]["WFDictionaryFieldValueItems"]
    return {item["WFKey"]["Value"]["string"]: item["WFValue"] for item in items}


def test_copied_shortcut_plist_structure() -> None:
    mod = _load_generator()
    plist = mod.build_copied_shortcut_plist()
    ids = [a["WFWorkflowActionIdentifier"].rsplit(".", 1)[-1] for a in plist["WFWorkflowActions"]]
    assert ids == [
        "gettext",
        "gettext",
        "getclipboard",
        "replace",
        "match",
        "getitemfromlist",
        "conditional",
        "downloadurl",
        "notification",
        "conditional",
        "notification",
        "conditional",
    ]
    actions = plist["WFWorkflowActions"]
    # Text normalisation reads the clipboard, not Shortcut Input.
    replace_input = actions[3]["WFWorkflowActionParameters"]["WFInput"]["Value"]["attachmentsByRange"]
    assert list(replace_input.values()) == [
        {"OutputName": "Clipboard", "OutputUUID": mod.U_CLIP, "Type": "ActionOutput"}
    ]
    assert actions[4]["WFWorkflowActionParameters"]["WFMatchTextPattern"] == mod.COPIED_MATCH_PATTERN
    source = _json_items(actions[7])["source"]
    assert source["Value"]["string"] == mod.COPIED_SOURCE
    assert len(mod.COPIED_SOURCE) <= 16  # relay truncates longer source labels
    # If / Otherwise / End If share one grouping identifier.
    modes = [
        a["WFWorkflowActionParameters"]["WFControlFlowMode"]
        for a in actions
        if a["WFWorkflowActionIdentifier"] == "is.workflow.actions.conditional"
    ]
    assert modes == [0, 1, 2]
    assert plist["WFWorkflowHasShortcutInputVariables"] is False
    assert [q["ActionIndex"] for q in plist["WFWorkflowImportQuestions"]] == [0, 1]


def test_sms_shortcut_keeps_iphone_source() -> None:
    mod = _load_generator()
    actions = mod.build_shortcut_plist()["WFWorkflowActions"]
    post = next(a for a in actions if a["WFWorkflowActionIdentifier"] == "is.workflow.actions.downloadurl")
    assert _json_items(post)["source"]["Value"]["string"] == "iPhone"


@pytest.mark.parametrize(
    ("clipboard", "expected"),
    [
        ("482913", "482913"),
        ("4829", "4829"),
        ("48291037", "48291037"),
        ("482 913", "482913"),
        ("482-913", "482913"),
        (" 482913\n", "482913"),
        ("123", None),
        ("123456789", None),
        ("Your verification code is 482913", None),
        ("https://example.test/verify/482913", None),
        ("48a913", None),
        ("+852 5555 1234", None),
        ("４８２９１３", None),
        ("", None),
    ],
)
def test_copied_shortcut_accepts_only_a_bare_code(clipboard: str, expected: str | None) -> None:
    mod = _load_generator()
    assert _simulate_copied_extract(mod, clipboard) == expected
