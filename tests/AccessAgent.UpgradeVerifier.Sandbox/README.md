# Homologação Ed25519 em Windows Sandbox

1. Em um diretório descartável, rode `node prepare.mjs <diretório>/fixture <ZIP sintético do agente> <BUILD-INFO.txt da fixture>`. Use o ZIP sintético da homologação v4, com configuração sem dispositivo real e sem credenciais reais. A chave raiz, as chaves de release e a chave Desktop são geradas em memória para esse conjunto de fixtures.
2. Rode `New-AccessAgentUpgradeTrustBundle.ps1` com feed local, a raiz sintética, o SHA da raiz, a chave Desktop sintética e o arquivo `fixture/policy-initial.json`. Coloque a saída em `<diretório>/prepared`. Preserve o nome `Avelri-AccessAgent-Trust.zip`.
3. Copie `test-integration.ps1`, `synthetic-legacy.ps1` e `Install-AccessAgentUpgradeTrust.ps1` para a raiz desse diretório. Copie também o `appsettings.json` do pacote sintético para a raiz. Crie uma subpasta `result`.
4. Abra um Windows Sandbox com rede desabilitada. Mapeie a raiz como `C:\UpgradeFixture` somente leitura e a subpasta de resultados como `C:\UpgradeResult` gravável. Execute `powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\UpgradeFixture\test-integration.ps1` como conta administrativa do convidado. O harness verifica a identidade do Sandbox antes de cadastrar o serviço sintético.
5. Leia `result/evidence.txt` ou `result/failure.txt`. O marcador final esperado é `SANDBOX_ED25519_INTEGRATION=PASS`. A interrupção é aplicada somente em uma cópia transitória do script no convidado. A retomada usa o script produzido pelo bundle.

## Complemento focal do bootstrap

Copie o bootstrap atualizado, o bundle sintético de confiança e a política rotacionada para um diretório descartável. Execute o renderizador com, nesta ordem, o caminho de AccessAgentTrustElevation.iss, o caminho de AvelriGestao-Production.iss e o diretório de fixtures. Ele gera arguments.txt a partir da expressão Pascal de produção e verifica o ramo de cancelamento do instalador.

Mapeie o diretório somente leitura em C:\UpgradeFixture e uma pasta de resultados gravável em C:\UpgradeResult. Rode test-bootstrap-focal.ps1 no Windows Sandbox sem rede. O harness chama o PowerShell com RunAs e usa a mesma expressão renderizada para o caso válido e para as substituições após o preflight. A conferência estática do ramo de cancelamento é separada do teste de consentimento UAC do instalador completo.
