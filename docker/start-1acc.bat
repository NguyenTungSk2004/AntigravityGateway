@echo off
setlocal
cd /d "%~dp0"

if not exist ".env" (
    copy ".env.example" ".env" >nul
    echo Created docker\.env from .env.example
)

echo Starting AntigravityGateway (1-account Docker stack)...
docker compose -f docker-compose.1acc.yml up -d --build
if errorlevel 1 (
    echo.
    echo [ERROR] Failed to start Docker containers. Make sure Docker Desktop is running.
    pause
    exit /b 1
)

echo.
echo [OK] Containers are up!
echo First time? Sign in your account with:
echo     docker exec -it agy-acc1 agy login --no-browser
echo.
echo Chat UI : http://localhost:5040/chat
echo Quota   : http://localhost:5040/v1/quota
echo Health  : http://localhost:5040/health
echo.
pause
