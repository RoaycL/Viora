import unittest
from unittest.mock import patch
from xml.etree import ElementTree

import check_mobile_ui as ui


LAUNCHER = """<hierarchy rotation="1">
    <node package="android" text="Quickstep isn’t responding"/>
    <node package="android" text="Wait" enabled="true" bounds="[0,10][50,60]" resource-id="android:id/aerr_wait"/>
</hierarchy>"""
HOME = '<hierarchy rotation="1"><node package="com.viora.viora" text="查看详情" bounds="[100,200][140,260]"/></hierarchy>'


class MobileRotationTests(unittest.TestCase):
    def test_only_a_matching_system_dialog_can_be_acknowledged(self):
        for owner, xml in [
            (ui.APP, LAUNCHER),
            ("com.android.launcher3.other", LAUNCHER),
            ("com.android.launcher3", LAUNCHER.replace("Quickstep", "Viora")),
            ("com.android.launcher3", LAUNCHER.replace("aerr_wait", "aerr_close")),
        ]:
            with self.subTest(owner=owner, xml=xml), patch.object(ui, "shell", return_value=
                    f"mCurrentFocus=Window{{1 u0 Application Not Responding: {owner}}}"):
                self.assertIsNone(ui.system_ui_wait(ElementTree.fromstring(xml)))

    def test_landscape_must_still_find_and_tap_the_real_button_after_wait(self):
        screens = iter([LAUNCHER, HOME])
        taps = []

        def adb(*args):
            if args[0] == "cat":
                return next(screens)
            if args[0] == "dumpsys":
                return "mCurrentFocus=Window{123 u0 Application Not Responding: com.android.launcher3}"
            if args[0] == "input":
                taps.append(args[2:])

        with patch.object(ui, "shell", adb), patch.object(ui, "capture"), patch.object(ui.time, "sleep"):
            ui.find("查看详情", click=True, rotation=1)
        self.assertEqual(taps, [("25", "35"), ("120", "230")])
