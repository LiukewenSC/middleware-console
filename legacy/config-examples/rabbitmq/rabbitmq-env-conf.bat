@echo off
REM RabbitMQ green-portable environment.
REM Loaded by rabbitmq-env.bat when RABBITMQ_CONF_ENV_FILE points here.
REM All paths are derived from this file's own location (%~dp0 = rabbitmq\),
REM never hardcoded, so the whole DB folder can be moved to another
REM drive/path and everything still resolves. (Plain relative paths would
REM NOT work: the server and rabbitmqctl run with different working dirs.)
REM db.ps1 sets RABBITMQ_BASE + RABBITMQ_CONF_ENV_FILE (+ ERLANG_HOME) before
REM calling any rabbitmq\sbin\*.bat, and generates run\rabbitmq-launch.cmd
REM with the same presets for the hidden server start. Do not double-click
REM rabbitmq\sbin\rabbitmq-server.bat directly - use db.bat / the panel.
for %%F in ("%~dp0..\erlang") do set "ERLANG_HOME=%%~fF"
for %%F in ("%~dp0..\data\rabbitmq") do set "RABBITMQ_BASE=%%~fF"
for %%F in ("%~dp0..\data\rabbitmq\db") do set "RABBITMQ_MNESIA_BASE=%%~fF"
for %%F in ("%~dp0..\logs\rabbitmq") do set "RABBITMQ_LOG_BASE=%%~fF"
for %%F in ("%~dp0rabbitmq") do set "RABBITMQ_CONFIG_FILE=%%~fF"
for %%F in ("%~dp0enabled_plugins") do set "RABBITMQ_ENABLED_PLUGINS_FILE=%%~fF"
set RABBITMQ_NODENAME=rabbit@localhost
REM NOTE: the Erlang cookie always lives at %USERPROFILE%\.erlang.cookie on
REM Windows (RabbitMQ resolves it from the OS user profile, ignoring HOME).
REM First start creates it; node and rabbitmqctl share it. See README.md 4.4.
set ERL_EPMD_ADDRESS=127.0.0.1
REM Optional: cap Erlang schedulers on a shared dev box (default = all cores).
REM set RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS=+S 2:2
