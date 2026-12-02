import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("phone_skill_sync", Path(__file__).resolve().parents[1] / "sync_skills.py")
sync = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sync)


class SkillSyncTests(unittest.TestCase):
    def test_check_is_read_only_and_apply_preserves_config_and_codex_entry(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            entry = "---\nname: remotetool-phone-control\n---\nCustom Codex instructions\n"
            (root / "SKILL.md").write_text(entry, encoding="utf-8")
            (root / "state").mkdir()
            (root / "state/config.json").write_text("private-config", encoding="utf-8")
            self.assertTrue(sync.synchronize(root, codex=True)["changed"])
            self.assertFalse((root / "scripts").exists())
            applied = sync.synchronize(root, codex=True, apply=True)
            self.assertFalse(applied["runtime_reload_verified"])
            self.assertEqual(entry, (root / "SKILL.md").read_text(encoding="utf-8"))
            self.assertEqual("private-config", (root / "state/config.json").read_text())
            self.assertEqual([], sync.synchronize(root, codex=True)["changed"])

    def test_refuses_unrelated_skill(self):
        with tempfile.TemporaryDirectory() as directory:
            (Path(directory) / "SKILL.md").write_text("name: another-skill", encoding="utf-8")
            with self.assertRaises(ValueError):
                sync.synchronize(directory, apply=True)

    def test_mid_sync_failure_rolls_back_completed_files(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "SKILL.md").write_text("name: remotetool-phone-control", encoding="utf-8")
            (root / "scripts").mkdir()
            original = root / "scripts/phone_mcp.py"
            original.write_text("original", encoding="utf-8")
            replace = sync.os.replace
            calls = 0
            def fail_second(source, target):
                nonlocal calls
                calls += 1
                if calls == 2:
                    raise OSError("injected replacement failure")
                replace(source, target)
            with patch.object(sync.os, "replace", side_effect=fail_second):
                with self.assertRaises(OSError):
                    sync.synchronize(root, codex=True, apply=True)
            self.assertEqual("original", original.read_text())
            self.assertFalse((root / "scripts/phone_ui.py").exists())
