import unittest
from examples.hello import get_message


class HelloTests(unittest.TestCase):
    def test_application_message(self):
        self.assertEqual(get_message(), "EMPTY_1 hosted execution is working.")


if __name__ == "__main__":
    unittest.main(verbosity=2)
