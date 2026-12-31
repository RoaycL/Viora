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
                self.assertIsNone(ui.system_dialog(ElementTree.fromstring(xml)))

    def run_landscape(self, owner, xml, emulator="1"):
        screens = iter([xml, HOME])
        actions = []

        def adb(*args):
            if args[0] == "cat":
                return next(screens)
            if args[0] == "dumpsys":
                return f"mCurrentFocus=Window{{123 u0 Application Not Responding: {owner}}}"
            if args[0] == "getprop":
                return emulator
            if args[0] in ("input", "am"):
                actions.append(args)

        with patch.object(ui, "shell", adb), patch.object(ui, "capture"), patch.object(ui.time, "sleep"):
            ui.find("查看详情", click=True, rotation=1)
        return actions

    def test_only_the_hung_launcher_is_stopped_before_finding_the_actual_button(self):
        self.assertEqual(self.run_landscape("com.android.launcher3", LAUNCHER), [
            ("am", "force-stop", "com.android.launcher3"), ("input", "tap", "120", "230")])
        with self.assertRaisesRegex(SystemExit, "disposable emulator"):
            self.run_landscape("com.android.launcher3", LAUNCHER, emulator="0")

    def test_system_ui_is_never_stopped(self):
        self.assertEqual(self.run_landscape("com.android.systemui", LAUNCHER.replace("Quickstep", "System UI")), [
            ("input", "tap", "25", "35"), ("input", "tap", "120", "230")])
