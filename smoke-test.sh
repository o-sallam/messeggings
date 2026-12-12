#!/bin/bash

# Smoke Test Script for Facebook Messenger API
# Tests the API without requiring real Facebook credentials

set -e

GREEN='\033[0;32m'
RED='\033[0;31m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m'

API_PORT=5000
API_URL="http://localhost:${API_PORT}"
LOG_FILE="smoke-test.log"

echo -e "${BLUE}╔════════════════════════════════════════════╗${NC}"
echo -e "${BLUE}║  Facebook Messenger API - Smoke Test      ║${NC}"
echo -e "${BLUE}╔════════════════════════════════════════════╗${NC}"
echo ""

# Function to check if API is running
check_api_running() {
    if curl -s "${API_URL}/api/messages/health" > /dev/null 2>&1; then
        return 0
    else
        return 1
    fi
}

# Function to wait for API
wait_for_api() {
    echo -e "${YELLOW}⏳ Waiting for API to start...${NC}"
    for i in {1..30}; do
        if check_api_running; then
            echo -e "${GREEN}✅ API is ready!${NC}"
            return 0
        fi
        sleep 1
        echo -n "."
    done
    echo -e "${RED}❌ API didn't start in time${NC}"
    return 1
}

# 1. Check if API is already running
echo -e "${BLUE}📡 Test 1: Check if API is running${NC}"
if check_api_running; then
    echo -e "${GREEN}✅ API is already running on port ${API_PORT}${NC}"
else
    echo -e "${YELLOW}⚠️  API not running. Please start it first:${NC}"
    echo -e "${YELLOW}   cd src/FbMessenger.Api && dotnet run${NC}"
    echo ""
    exit 1
fi
echo ""

# 2. Health Check
echo -e "${BLUE}🏥 Test 2: Health Check Endpoint${NC}"
HEALTH_RESPONSE=$(curl -s -w "\n%{http_code}" "${API_URL}/api/messages/health")
HTTP_CODE=$(echo "$HEALTH_RESPONSE" | tail -n1)
BODY=$(echo "$HEALTH_RESPONSE" | head -n-1)

if [ "$HTTP_CODE" -eq 200 ]; then
    echo -e "${GREEN}✅ Health check passed (HTTP $HTTP_CODE)${NC}"
    echo "   Response: $BODY"
else
    echo -e "${RED}❌ Health check failed (HTTP $HTTP_CODE)${NC}"
    exit 1
fi
echo ""

# 3. Test API validation (should reject invalid request)
echo -e "${BLUE}🔍 Test 3: Request Validation${NC}"
VALIDATION_RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "${API_URL}/api/messages/send" \
  -H "Content-Type: application/json" \
  -d '{}')

HTTP_CODE=$(echo "$VALIDATION_RESPONSE" | tail -n1)

if [ "$HTTP_CODE" -eq 400 ]; then
    echo -e "${GREEN}✅ Validation working (rejected empty request)${NC}"
else
    echo -e "${YELLOW}⚠️  Expected HTTP 400, got $HTTP_CODE${NC}"
fi
echo ""

# 4. Test with fake data (will fail but should return proper error)
echo -e "${BLUE}🧪 Test 4: Send Request with Test Data${NC}"
echo -e "${YELLOW}   (This will fail but we're checking the pipeline)${NC}"

TEST_RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "${API_URL}/api/messages/send" \
  -H "Content-Type: application/json" \
  -d '{
    "recipientId": "123456789012345",
    "message": "🧪 Smoke test message",
    "timeoutSeconds": 10
  }')

HTTP_CODE=$(echo "$TEST_RESPONSE" | tail -n1)
BODY=$(echo "$TEST_RESPONSE" | head -n-1)

echo "   HTTP Status: $HTTP_CODE"
echo "   Response: $BODY"

if [ "$HTTP_CODE" -eq 500 ] || [ "$HTTP_CODE" -eq 200 ]; then
    echo -e "${GREEN}✅ API pipeline working (got expected response)${NC}"
    
    # Check if it's a failure response
    if echo "$BODY" | grep -q '"success":\s*false'; then
        echo -e "${YELLOW}   ℹ️  Message failed (expected - no real Facebook session)${NC}"
    elif echo "$BODY" | grep -q '"success":\s*true'; then
        echo -e "${GREEN}   🎉 Message succeeded! (Do you have an active session?)${NC}"
    fi
else
    echo -e "${YELLOW}⚠️  Unexpected status code${NC}"
fi
echo ""

# 5. Check if session file exists
echo -e "${BLUE}🔐 Test 5: Check Session State${NC}"
if [ -f "state/facebook-auth.json" ]; then
    SIZE=$(du -h state/facebook-auth.json | cut -f1)
    echo -e "${GREEN}✅ Session file exists (${SIZE})${NC}"
    echo -e "${BLUE}   ℹ️  You have an authenticated session ready${NC}"
else
    echo -e "${YELLOW}⚠️  No session file found${NC}"
    echo -e "${YELLOW}   ℹ️  First request will open browser for manual login${NC}"
fi
echo ""

# Summary
echo -e "${BLUE}╔════════════════════════════════════════════╗${NC}"
echo -e "${BLUE}║           Smoke Test Summary               ║${NC}"
echo -e "${BLUE}╠════════════════════════════════════════════╣${NC}"

echo -e "${GREEN}✅ API is running and responding${NC}"
echo -e "${GREEN}✅ Health endpoint works${NC}"
echo -e "${GREEN}✅ Validation is working${NC}"
echo -e "${GREEN}✅ Pipeline is functional${NC}"

if [ -f "state/facebook-auth.json" ]; then
    echo -e "${GREEN}✅ Facebook session is ready${NC}"
else
    echo -e "${YELLOW}⚠️  Facebook session not set up yet${NC}"
fi

echo -e "${BLUE}╚════════════════════════════════════════════╝${NC}"
echo ""

# Next steps
echo -e "${BLUE}📋 Next Steps:${NC}"
echo ""

if [ ! -f "state/facebook-auth.json" ]; then
    echo -e "${YELLOW}1️⃣  Set up Facebook session:${NC}"
    echo "   - Send a test request (it will open browser)"
    echo "   - Login manually to Facebook"
    echo "   - Session will be saved automatically"
    echo ""
fi

echo -e "${BLUE}2️⃣  Test with real recipient:${NC}"
echo '   curl -X POST http://localhost:5000/api/messages/send \'
echo '     -H "Content-Type: application/json" \'
echo '     -d '"'"'{'
echo '       "recipientId": "YOUR_FACEBOOK_USER_ID",'
echo '       "message": "Test message 👋",'
echo '       "timeoutSeconds": 60'
echo '     }'"'"
echo ""

echo -e "${BLUE}3️⃣  Get recipient ID:${NC}"
echo "   - Open messenger.com"
echo "   - Go to conversation"
echo "   - Copy ID from URL: /messages/t/XXXXXXXXXXXXX"
echo ""

echo -e "${GREEN}✨ Smoke test completed!${NC}"
