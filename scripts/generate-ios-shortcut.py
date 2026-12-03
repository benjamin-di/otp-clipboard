#!/usr/bin/env python3
"""Generate an unsigned Apple Shortcuts (.shortcut) binary plist for forwarding SMS OTPs.

Zero secrets are embedded: iOS Import Questions prompt the user for their Relay API URL
and write token on import. Sign the output on macOS with:

    shortcuts sign --mode anyone --input Forward-OTP.unsigned.shortcut --output Forward-OTP.shortcut
"""

from __future__ import annotations

import argparse
import plistlib
from pathlib import Path

U_URL = "11111111-1111-4111-8111-111111111101"
U_TOK = "11111111-1111-4111-8111-111111111102"
U_MATCH = "11111111-1111-4111-8111-111111111103"
U_FIRST = "11111111-1111-4111-8111-111111111104"
G_IF = "22222222-2222-4222-8222-222222222201"


def _token_string(prefix: str, attachment: dict[str, str]) -> dict[str, object]:
    pos = len(prefix)
    return {
        "Value": {
            "attachmentsByRange": {f"{{{pos}, 1}}": attachment},
            "string": f"{prefix}\ufffc",
        },
        "WFSerializationType": "WFTextTokenString",
    }


def _dict_text_item(key: str, value: object) -> dict[str, object]:
    if isinstance(value, str):
        val_obj: dict[str, object] = {
            "Value": {"string": value},
            "WFSerializationType": "WFTextTokenString",
        }
    else:
        val_obj = value  # already a WFTextTokenString
    return {
        "WFItemType": 0,
        "WFKey": {
            "Value": {"string": key},
            "WFSerializationType": "WFTextTokenString",
        },
        "WFValue": val_obj,
    }


def build_shortcut_plist() -> dict[str, object]:
    url_ref = {"OutputName": "Text", "OutputUUID": U_URL, "Type": "ActionOutput"}
    tok_ref = {"OutputName": "Text", "OutputUUID": U_TOK, "Type": "ActionOutput"}
    match_ref = {"OutputName": "Matches", "OutputUUID": U_MATCH, "Type": "ActionOutput"}
    first_ref = {"OutputName": "Item from List", "OutputUUID": U_FIRST, "Type": "ActionOutput"}

    actions: list[dict[str, object]] = [
        # 0: Relay API URL (populated via Import Question 1)
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.gettext",
            "WFWorkflowActionParameters": {
                "UUID": U_URL,
                "WFTextActionText": "https://relay.example.com/otp/api/otp",
            },
        },
        # 1: Write Bearer Token (populated via Import Question 2)
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.gettext",
            "WFWorkflowActionParameters": {
                "UUID": U_TOK,
                "WFTextActionText": "",
            },
        },
        # 2: Extract 4-8 digit OTP from incoming Shortcut Input (SMS text)
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.text.match",
            "WFWorkflowActionParameters": {
                "UUID": U_MATCH,
                "WFMatchTextPattern": r"\b[0-9]{4,8}\b",
                "text": _token_string("", {"Type": "ExtensionInput"}),
            },
        },
        # 3: Take the first match
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.getitemfromlist",
            "WFWorkflowActionParameters": {
                "UUID": U_FIRST,
                "WFInput": {
                    "Value": match_ref,
                    "WFSerializationType": "WFTextTokenAttachment",
                },
                "WFItemSpecifier": "First Item",
            },
        },
        # 4: If Item from List has any value
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.conditional",
            "WFWorkflowActionParameters": {
                "GroupingIdentifier": G_IF,
                "WFCondition": 100,
                "WFControlFlowMode": 0,
                "WFInput": {
                    "Type": "Variable",
                    "Variable": {
                        "Value": first_ref,
                        "WFSerializationType": "WFTextTokenAttachment",
                    },
                },
            },
        },
        # 5: POST JSON {"code": "<first>", "source": "iPhone"} with Authorization: Bearer <token>
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.downloadurl",
            "WFWorkflowActionParameters": {
                "ShowHeaders": True,
                "WFHTTPBodyType": "Json",
                "WFHTTPHeaders": {
                    "Value": {
                        "WFDictionaryFieldValueItems": [
                            _dict_text_item("Authorization", _token_string("Bearer ", tok_ref)),
                            _dict_text_item("Content-Type", "application/json"),
                        ]
                    },
                    "WFSerializationType": "WFDictionaryFieldValue",
                },
                "WFHTTPMethod": "POST",
                "WFJSONValues": {
                    "Value": {
                        "WFDictionaryFieldValueItems": [
                            _dict_text_item("code", _token_string("", first_ref)),
                            _dict_text_item("source", "iPhone"),
                        ]
                    },
                    "WFSerializationType": "WFDictionaryFieldValue",
                },
                "WFURL": _token_string("", url_ref),
            },
        },
        # 6: End If
        {
            "WFWorkflowActionIdentifier": "is.workflow.actions.conditional",
            "WFWorkflowActionParameters": {
                "GroupingIdentifier": G_IF,
                "WFControlFlowMode": 2,
            },
        },
    ]

    return {
        "WFWorkflowActions": actions,
        "WFWorkflowClientVersion": "2605.0.5",
        "WFWorkflowHasOutputFallback": False,
        "WFWorkflowHasShortcutInputVariables": True,
        "WFWorkflowIcon": {
            "WFWorkflowIconGlyphNumber": 59746,
            "WFWorkflowIconStartColor": 4282601983,
        },
        "WFWorkflowImportQuestions": [
            {
                "ActionIndex": 0,
                "Category": "Parameter",
                "DefaultValue": "https://relay.example.com/otp/api/otp",
                "ParameterKey": "WFTextActionText",
                "Text": "Relay API URL (e.g. https://your-host/otp/api/otp)",
            },
            {
                "ActionIndex": 1,
                "Category": "Parameter",
                "DefaultValue": "",
                "ParameterKey": "WFTextActionText",
                "Text": "Write token (paste from your OTP Relay page or password manager)",
            },
        ],
        "WFWorkflowInputContentItemClasses": ["WFStringContentItem"],
        "WFWorkflowMinimumClientVersion": 900,
        "WFWorkflowMinimumClientVersionString": "900",
        "WFWorkflowOutputContentItemClasses": [],
        "WFWorkflowTypes": [],
    }


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate unsigned Forward-OTP.shortcut plist.")
    parser.add_argument(
        "-o",
        "--output",
        type=Path,
        default=Path("Forward-OTP.unsigned.shortcut"),
        help="Output path for the binary plist",
    )
    args = parser.parse_args()
    data = build_shortcut_plist()
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("wb") as handle:
        plistlib.dump(data, handle, fmt=plistlib.FMT_BINARY)
    print(f"Wrote unsigned shortcut plist to {args.output}")


if __name__ == "__main__":
    main()
