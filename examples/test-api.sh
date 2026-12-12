#!/bin/bash

# Simple test script for Facebook Messenger API

API_URL="http://localhost:5000"

echo "🧪 Testing Facebook Messenger API..."
echo ""

# Colors for output
GREEN='\033[0;32m'
RED='\033[0;31m'
YELLOW='\033[1;33m'
NC='\033[0m' # No Color

# 1. Health Check
echo "1️⃣  Testing Health Endpoint..."
HEALTH_RESPONSE=$(curl -s -w "\n%{http_code}" "${API_URL}/api/messages/health")
HTTP_CODE=$(echo "$HEALTH_RESPONSE" | tail -n1)
BODY=$(echo "$HEALTH_RESPONSE" | head -n-1)

if [ "$HTTP_CODE" -eq 200 ]; then
    echo -e "${GREEN}✅ Health check passed${NC}"
    echo "   Response: $BODY"
else
    echo -e "${RED}❌ Health check failed (HTTP $HTTP_CODE)${NC}"
    exit 1
fi

echo ""

# 2. Check if recipient ID is provided
if [ -z "$1" ]; then
    echo -e "${YELLOW}⚠️  No recipient ID provided${NC}"
    echo ""
    echo "Usage:"
    echo "  ./test-api.sh <RECIPIENT_ID> [MESSAGE]"
    echo ""
    echo "Example:"
    echo "  ./test-api.sh 100012345678901 \"مرحباً! 👋\""
    echo ""
    exit 0
fi

RECIPIENT_ID="$1"
MESSAGE="${2:-مرحباً! 👋 هذه رسالة اختبارية من السكربت}"

echo "2️⃣  Sending test message..."
echo "   Recipient: $RECIPIENT_ID"
echo "   Message: $MESSAGE"
echo ""

SEND_RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "${API_URL}/api/messages/send" \
  -H "Content-Type: application/json" \
  -d "{
    \"recipientId\": \"$RECIPIENT_ID\",
    \"message\": \"$MESSAGE\",
    \"timeoutSeconds\": 60
  }")

HTTP_CODE=$(echo "$SEND_RESPONSE" | tail -n1)
BODY=$(echo "$SEND_RESPONSE" | head -n-1)

echo "   HTTP Status: $HTTP_CODE"
echo "   Response: $BODY"
echo ""

if [ "$HTTP_CODE" -eq 200 ]; then
    SUCCESS=$(echo "$BODY" | grep -o '"success":\s*true')
    if [ -n "$SUCCESS" ]; then
        echo -e "${GREEN}✅ Message sent successfully!${NC}"
    else
        echo -e "${RED}❌ Message sending failed${NC}"
        exit 1
    fi
else
    echo -e "${RED}❌ API request failed (HTTP $HTTP_CODE)${NC}"
    exit 1
fi

echo ""
echo "🎉 All tests passed!"
