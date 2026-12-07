import json
import sys
from pathlib import Path

from proxy.tg_ws_proxy import main


if __name__ == "__main__":
    config = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    sys.argv = [
        sys.argv[0],
        "--host", "127.0.0.1",
        "--port", "1443",
        "--secret", config["secret"],
    ]
    main()
