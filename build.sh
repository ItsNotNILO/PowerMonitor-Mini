#!/bin/bash
# Compila o APK do PowerMonitor Mini (Release, assinado com a chave local do projeto)
# e confere o APK gerado antes de entregar.
#
# Histórico dos gates (cada um nasceu de um defeito real no aparelho real):
# - 0.1.0: DOIS ícones no launcher (activity no manifesto E no atributo), um não abria.
#   Gate: exatamente 1 launchable-activity, classe presente no dex, assinatura válida.
# - 0.1.2: UnsatisfiedLinkError em MainActivity.n_onCreate — o build INCREMENTAL gerou
#   libxamarin-app.so sem os símbolos JNI Java_* (marshal_methods_number_of_classes=1,
#   contra 323 na 0.1.1 que abria; lib 746 KB contra 1.042 KB). Build limpo do mesmo
#   código regenerou os 604 símbolos. Correção: build SEMPRE limpo (bin/obj apagados)
#   + gate conferindo provider do runtime, libs nativas essenciais e o símbolo JNI
#   do onCreate da activity lançável dentro do APK final.
#
# GATE_APK=/caminho/app.apk ./build.sh  -> só roda o gate num APK existente (prova/teste).
# TEST_BUILD=1 ./build.sh -> versão de TESTE, com gravador (símbolo TEST_BUILD),
# saída PowerMonitorMini-<versão>-TESTE.apk. Sem isso, APK limpo, sem gravador,
# e o gate prova a ausência dele no dex/assemblies.
# O gate confere a impressão digital do certificado oficial: APK assinado com
# chave de teste (ou qualquer outra) é reprovado. Quem compila com chave própria
# aponta EXPECTED_CERT_SHA256 para a impressão da própria chave.
set -euo pipefail
cd "$(dirname "$0")"
export TMPDIR="${TMPDIR:-$HOME}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
# Caminhos configuráveis por ambiente; os padrões são os do ambiente do mantenedor.
export JAVA_HOME="${JAVA_HOME:-$HOME/workspace/toolchains/jdk17}"
export ANDROID_SDK_ROOT="${ANDROID_SDK_ROOT:-$HOME/workspace/toolchains/android-sdk}"
export ANDROID_HOME="$ANDROID_SDK_ROOT"
export PATH="$JAVA_HOME/bin:$PATH"
DOTNET="${DOTNET:-$HOME/workspace/toolchains/dotnet10/dotnet}"
[ -x "$DOTNET" ] || DOTNET="$(command -v dotnet || true)"
[ -n "$DOTNET" ] && [ -x "$DOTNET" ] || { echo "ERRO: dotnet não encontrado (defina DOTNET=/caminho/dotnet)"; exit 1; }
CSPROJ="src/PowerMonitor.Mini.Android/PowerMonitor.Mini.Android.csproj"
# nome de saída sai da versão do csproj (nunca mentir a versão no nome do arquivo)
VERSION="$(sed -n 's:.*<ApplicationDisplayVersion>\([^<]*\)</ApplicationDisplayVersion>.*:\1:p' "$CSPROJ" | head -1)"
[ -n "$VERSION" ] || { echo "ERRO: ApplicationDisplayVersion não encontrada no csproj"; exit 1; }
TEST_BUILD_PROP=false
[ "${TEST_BUILD:-}" = "1" ] || [ "${TEST_BUILD:-}" = "true" ] && TEST_BUILD_PROP=true

if [ -n "${GATE_APK:-}" ]; then
  APK="$GATE_APK"
  [ -f "$APK" ] || { echo "ERRO: GATE_APK não existe: $APK"; exit 1; }
  echo "Modo gate: conferindo $APK (sem compilar)"
else
  # testes primeiro: APK não sai com a suíte vermelha
  "$DOTNET" run --project tests/PowerMonitor.Mini.Tests || { echo "ERRO: testes falharam, build abortado"; exit 1; }
  # Build SEMPRE limpo: o incremental já gerou libxamarin-app.so sem registro JNI (0.1.2).
  rm -rf src/PowerMonitor.Mini.Android/bin src/PowerMonitor.Mini.Android/obj
  # A chave de assinatura oficial NÃO faz parte do repositório. O mantenedor aponta
  # KEYSTORE e KEYSTORE_PASS_FILE para os arquivos guardados fora do repo; sem eles,
  # o APK sai com assinatura de teste (instala, mas não atualiza por cima do oficial).
  KEYSTORE="${KEYSTORE:-$PWD/powermonitor-mini.keystore}"
  KEYSTORE_PASS_FILE="${KEYSTORE_PASS_FILE:-$PWD/.keystore-pass}"
  if [ -f "$KEYSTORE" ] && [ -f "$KEYSTORE_PASS_FILE" ]; then
    PASS="$(head -1 "$KEYSTORE_PASS_FILE")"
    # senha da keystore por variável de ambiente (propriedade MSBuild), nunca em argv
    AndroidSigningKeyPass="$PASS" AndroidSigningStorePass="$PASS" \
    "$DOTNET" publish "$CSPROJ" -c Release \
      -p:AndroidSdkDirectory="$ANDROID_SDK_ROOT" \
      -p:JavaSdkDirectory="$JAVA_HOME" \
      -p:AndroidKeyStore=true \
      -p:AndroidSigningKeyStore="$KEYSTORE" \
      -p:AndroidSigningKeyAlias=powermonitor-mini \
    -p:TestBuild="$TEST_BUILD_PROP"
  else
    echo "AVISO: chave de assinatura oficial não encontrada — APK com assinatura de teste (não atualiza por cima do oficial)."
    EXPECTED_CERT_SHA256="${EXPECTED_CERT_SHA256:-any}"
    "$DOTNET" publish "$CSPROJ" -c Release \
      -p:AndroidSdkDirectory="$ANDROID_SDK_ROOT" \
      -p:JavaSdkDirectory="$JAVA_HOME" \
      -p:TestBuild="$TEST_BUILD_PROP"
  fi
  # APK assinado mais recente (find|head-1 podia pegar um velho de build anterior)
  APK="$(find src/PowerMonitor.Mini.Android/bin/Release -name '*-Signed.apk' -printf '%T@ %p\n' | sort -nr | head -1 | cut -d' ' -f2-)"
  [ -n "$APK" ] && [ -f "$APK" ] || { echo "ERRO: APK assinado não encontrado"; exit 1; }
fi

# ---------- gate do APK (falha o build se algo estiver errado) ----------
BUILD_TOOLS="$(ls -d "$ANDROID_SDK_ROOT"/build-tools/*/ | sort -V | tail -1)"
BADGING="$("$BUILD_TOOLS/aapt" dump badging "$APK")"
LAUNCHABLE_COUNT="$(printf '%s\n' "$BADGING" | grep -c '^launchable-activity:' || true)"
if [ "$LAUNCHABLE_COUNT" != "1" ]; then
  echo "ERRO: APK com $LAUNCHABLE_COUNT launchable-activity (esperado exatamente 1):"
  printf '%s\n' "$BADGING" | grep '^launchable-activity:' || true
  exit 1
fi
LAUNCHABLE="$(printf '%s\n' "$BADGING" | sed -n "s/^launchable-activity: name='\([^']*\)'.*/\1/p")"
if [ -z "${GATE_APK:-}" ]; then
  printf '%s\n' "$BADGING" | grep -q "versionName='$VERSION'" \
    || { echo "ERRO: versionName do APK difere do csproj ($VERSION)"; exit 1; }
fi
# versionCode/debuggable/permissões/backup: o que o gate não conferia e podia regredir calado
EXPECTED_CODE="$(sed -n 's:.*<ApplicationVersion>\([^<]*\)</ApplicationVersion>.*:\1:p' "$CSPROJ" | head -1)"
if [ -z "${GATE_APK:-}" ] && [ -n "$EXPECTED_CODE" ]; then
  printf '%s\n' "$BADGING" | grep -q "versionCode='$EXPECTED_CODE'" \
    || { echo "ERRO: versionCode do APK difere do csproj ($EXPECTED_CODE)"; exit 1; }
fi
printf '%s\n' "$BADGING" | grep -q "application-debuggable" \
  && { echo "ERRO: APK debuggable (Release não pode ser)"; exit 1; }
PERMS="$(printf '%s\n' "$BADGING" | grep '^uses-permission:' || true)"
[ "$PERMS" = "uses-permission: name='android.permission.INTERNET'" ] \
  || { echo "ERRO: permissões inesperadas no APK:"; printf '%s\n' "$PERMS"; exit 1; }
APK_ABS="$(readlink -f "$APK")"
TMPDEX="$(mktemp -d)"
trap 'rm -rf "$TMPDEX"' EXIT
# a classe do ícone tem que existir de verdade no dex (o fantasma da 0.1.0 não existia)
(cd "$TMPDEX" && unzip -o -q "$APK_ABS" 'classes*.dex')
CLASS_PATH="L$(printf '%s' "$LAUNCHABLE" | tr '.' '/');"
FOUND=0
for dex in "$TMPDEX"/classes*.dex; do
  # despeja em arquivo antes do grep: com pipefail, grep -q fechando o cano cedo
  # faz o dexdump morrer de SIGPIPE e o gate reprovar um APK bom
  "$BUILD_TOOLS/dexdump" "$dex" > "$TMPDEX/dex.txt" 2>/dev/null || true
  if grep -qF "Class descriptor  : '$CLASS_PATH'" "$TMPDEX/dex.txt"; then FOUND=1; fi
done
[ "$FOUND" = "1" ] || { echo "ERRO: classe $LAUNCHABLE não existe no dex"; exit 1; }
# provider que inicializa o runtime .NET antes da Activity (sem ele: UnsatisfiedLinkError)
MANIFEST="$("$BUILD_TOOLS/aapt" dump xmltree "$APK" AndroidManifest.xml)"
printf '%s\n' "$MANIFEST" | grep -q 'mono.MonoRuntimeProvider' \
  || { echo "ERRO: MonoRuntimeProvider ausente do AndroidManifest"; exit 1; }
printf '%s\n' "$MANIFEST" | grep -A2 'allowBackup' | grep -q '0x0' \
  || printf '%s\n' "$MANIFEST" | grep -q 'allowBackup.*false' \
  || { echo "ERRO: allowBackup não está false no manifesto (senha não pode ir para backup)"; exit 1; }
# bibliotecas nativas essenciais + símbolo JNI do onCreate (o defeito da 0.1.2)
(cd "$TMPDEX" && unzip -o -q "$APK_ABS" 'lib/*')
for lib in libmonodroid.so libmonosgen-2.0.so libxamarin-app.so libassembly-store.so; do
  [ -f "$TMPDEX/lib/arm64-v8a/$lib" ] \
    || { echo "ERRO: biblioteca nativa essencial ausente: lib/arm64-v8a/$lib"; exit 1; }
done
# Java_<pacote_classe>_n_1onCreate: '.' vira '_', '_' vira '_1' (regra JNI)
JNI_CLASS="$(printf '%s' "$LAUNCHABLE" | sed 's/_/_1/g; s/\./_/g')"
JNI_SYMBOL="Java_${JNI_CLASS}_n_1onCreate"
nm -D "$TMPDEX/lib/arm64-v8a/libxamarin-app.so" > "$TMPDEX/symbols.txt" 2>/dev/null || true
grep -q " T $JNI_SYMBOL\$" "$TMPDEX/symbols.txt" \
  || { echo "ERRO: símbolo JNI $JNI_SYMBOL ausente em libxamarin-app.so (app não abriria: UnsatisfiedLinkError)"; exit 1; }
CERTS="$("$BUILD_TOOLS/apksigner" verify --print-certs "$APK")" \
  || { echo "ERRO: assinatura do APK inválida"; exit 1; }
# impressão digital do certificado oficial (pública de propósito: é assim que
# qualquer pessoa confere que o APK é o oficial). Chave de teste reprova aqui.
EXPECTED_CERT_SHA256="${EXPECTED_CERT_SHA256:-9615ed4c43cbedc33df5c666b5fdb423b35dbf64acd01924afaff21ccb68d922}"
ACTUAL_CERT_SHA256="$(printf '%s\n' "$CERTS" | sed -n 's/.*certificate SHA-256 digest: //p' | head -1)"
if [ "$EXPECTED_CERT_SHA256" != "any" ]; then
  [ "$ACTUAL_CERT_SHA256" = "$EXPECTED_CERT_SHA256" ] \
    || { echo "ERRO: certificado do APK ($ACTUAL_CERT_SHA256) não é o oficial ($EXPECTED_CERT_SHA256) — chave de teste ou errada"; exit 1; }
fi
# gravador de teste: presente só na compilação de teste, ausente (zero) na limpa.
# Procura nos textos do dex e das assemblies empacotadas (UTF-8 e UTF-16).
EXPECT_RECORDER="${EXPECT_RECORDER:-}"
if [ -z "$EXPECT_RECORDER" ] && [ -z "${GATE_APK:-}" ]; then
  EXPECT_RECORDER="${TEST_BUILD:-0}"
fi
if [ -n "$EXPECT_RECORDER" ]; then
  RECORDER_HITS=0
  for blob in "$TMPDEX"/classes*.dex; do
    [ -f "$blob" ] || continue
    for mode in "" "-el"; do
      # shellcheck disable=SC2086
      HITS="$(strings $mode "$blob" | grep -cE 'Gravar teste|TestRecorder|TestLogProvider|POWERMONITOR-MINI-TESTE-LOG|powermonitor\.mini\.testlog' || true)"
      RECORDER_HITS=$((RECORDER_HITS + HITS))
    done
  done
  MANIFEST_HITS="$(printf '%s\n' "$MANIFEST" | grep -cE 'TestLogProvider|powermonitor\.mini\.testlog' || true)"
  RECORDER_HITS=$((RECORDER_HITS + MANIFEST_HITS))
  if [ -z "${GATE_APK:-}" ]; then
    APP_DLL="src/PowerMonitor.Mini.Android/bin/Release/net10.0-android/PowerMonitor.Mini.Android.dll"
    [ -f "$APP_DLL" ] || { echo "ERRO: DLL intermediária não encontrada para o gate do gravador"; exit 1; }
    for mode in "" "-el"; do
      # shellcheck disable=SC2086
      HITS="$(strings $mode "$APP_DLL" | grep -cE 'Gravar teste|TestRecorder|TestLogProvider|POWERMONITOR-MINI-TESTE-LOG|powermonitor\.mini\.testlog' || true)"
      RECORDER_HITS=$((RECORDER_HITS + HITS))
    done
  fi
  if [ "$EXPECT_RECORDER" = "1" ] || [ "$EXPECT_RECORDER" = "true" ]; then
    [ "$RECORDER_HITS" -gt 0 ] \
      || { echo "ERRO: versão de teste sem o gravador no APK"; exit 1; }
    echo "Gate gravador: presente na versão de teste ($RECORDER_HITS textos)."
  else
    [ "$RECORDER_HITS" = "0" ] \
      || { echo "ERRO: gravador de teste vazou para o APK limpo ($RECORDER_HITS textos)"; exit 1; }
    echo "Gate gravador: ausente do APK limpo (0 textos)."
  fi
fi
echo "Gate OK: 1 launchable-activity ($LAUNCHABLE), classe no dex, MonoRuntimeProvider, libs nativas, símbolo JNI $JNI_SYMBOL, assinatura oficial ($ACTUAL_CERT_SHA256)."

if [ -n "${GATE_APK:-}" ]; then
  echo "Gate aprovado para $APK"
  exit 0
fi
OUT_DIR="${OUT_DIR:-$PWD/dist}"
mkdir -p "$OUT_DIR"
SUFFIX=""
[ "${TEST_BUILD:-}" = "1" ] || [ "${TEST_BUILD:-}" = "true" ] && SUFFIX="-TESTE"
OUT="$OUT_DIR/PowerMonitorMini-$VERSION$SUFFIX.apk"
cp "$APK" "$OUT"
echo "APK: $OUT ($(stat -c%s "$OUT") bytes, sha256 $(sha256sum "$OUT" | cut -d' ' -f1))"
