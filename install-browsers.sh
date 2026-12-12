#!/bin/bash
set -e

echo "🔧 Installing Playwright Chromium browser..."

# Find the Playwright Node.js CLI
PLAYWRIGHT_CLI=$(find ~/.nuget/packages/microsoft.playwright -path "*/.playwright/package/cli.js" 2>/dev/null | head -1)

if [ -z "$PLAYWRIGHT_CLI" ]; then
    echo "❌ Playwright CLI not found. Running dotnet restore first..."
    dotnet restore
    PLAYWRIGHT_CLI=$(find ~/.nuget/packages/microsoft.playwright -path "*/.playwright/package/cli.js" 2>/dev/null | head -1)
fi

if [ -z "$PLAYWRIGHT_CLI" ]; then
    echo "❌ Still can't find Playwright. Make sure packages are restored correctly."
    exit 1
fi

echo "✅ Found Playwright at: $PLAYWRIGHT_CLI"
echo "📦 Installing Chromium (this may take a few minutes)..."

node "$PLAYWRIGHT_CLI" install chromium

echo ""
echo "✅ Chromium installed successfully!"
echo ""
echo "🚀 You can now run the API:"
echo "   cd src/FbMessenger.Api"
echo "   dotnet run"
echo ""
echo "📖 Then visit http://localhost:5000/swagger"
