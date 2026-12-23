"""Deployment health probe for the MCP stock server.

deploy_mcp_stock_docker.ps1 pipes this file into the running container
(`docker exec -i <container> python -`), so the image needs no extra file.
It uses the MCP SDK's own client to start a fresh server process over stdio
from the deployed image and environment, then does the full staged handshake:
initialize (protocol and capabilities negotiated by the SDK), the initialized
notification, and tools/list.

Exit code 0 only if the server advertises the tools capability and lists
get_stock_price (exact name) within the timeout; 1 otherwise, with the reason
on stderr.
"""

import asyncio
import os
import sys

from mcp import ClientSession, StdioServerParameters
from mcp.client.stdio import stdio_client

SERVER_SCRIPT = "/app/mcp_stock_server.py"
REQUIRED_TOOL = "get_stock_price"
TIMEOUT_SECONDS = 20


async def probe() -> str:
    # Pass the container's full environment (the SDK's default is a restricted one),
    # so the probed server sees MCP_SERVER_NAME, LOG_LEVEL and the rest as deployed.
    params = StdioServerParameters(command=sys.executable, args=[SERVER_SCRIPT], env=dict(os.environ))
    async with stdio_client(params) as (read, write):
        async with ClientSession(read, write) as session:
            init = await session.initialize()
            if init.capabilities.tools is None:
                raise RuntimeError("server did not advertise the tools capability")
            tools = await session.list_tools()
            names = [tool.name for tool in tools.tools]
            if REQUIRED_TOOL not in names:
                raise RuntimeError(f"{REQUIRED_TOOL} not listed (tools: {names})")
            return f"protocol {init.protocolVersion}; tools: {', '.join(names)}"


def main() -> int:
    try:
        summary = asyncio.run(asyncio.wait_for(probe(), TIMEOUT_SECONDS))
    except asyncio.TimeoutError:
        print(f"MCP handshake timed out after {TIMEOUT_SECONDS}s", file=sys.stderr)
        return 1
    except Exception as exc:
        print(f"MCP handshake failed: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 1
    print(f"MCP OK: {summary}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
