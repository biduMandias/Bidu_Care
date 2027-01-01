# Bidu Care

Software pessoal de limpeza e manutenção do Windows 10, em português.
Documento do projeto e decisões: `~/workspace/your_files/bidu-care-projeto.md`.
Mockups aprovados: `~/workspace/your_files/bidu-care-mockups/`.

## v1.2.7 — ícone novo

Mascote sobre o escudo ciano com check e a vassoura atrás, no executável, instalador, atalhos, janela e barra lateral.

## v1.2.6 — mais navegadores detectados

Detecção ampliada: Arc (pasta MSIX em Packages), Tor Browser
(portátil, só cache — nada de cookies/histórico), Waterfox,
LibreWolf, Zen Browser, Floorp (família Firefox no Roaming),
Yandex Browser, Chromium, Naver Whale e Maxthon (família
Chromium no Local). Só os instalados aparecem, checkbox
individual na tela Cuidar e categorias na Limpeza como os
demais; privacidade desmarcada, senhas nunca tocadas.

## v1.2.5 — navegadores individuais na tela Cuidar

O checkbox genérico "Cache de navegadores" saiu da tela Cuidar:
agora há um checkbox por navegador detectado (Chrome, Edge,
Firefox, Brave, Opera, Opera GX, Vivaldi — só instalados), e só
os marcados entram na análise (cache e, com Privacidade marcada,
cookies/histórico só deles). Seleção salva em settings.json como
lista de desligados (`DisabledScanBrowsers`); navegador novo
entra ligado por padrão.

## v1.2.4 — correção de segurança nas sobras do Desinstalador

Caso real: após desinstalar um programa, ele some da lista e a
tela selecionava o primeiro programa visível, mostrando as sobras
sob o nome dele; ao remover, a revarredura era feita nesse outro
programa e a pasta de instalação dele (53 GB) entrou pré-marcada.
Correções: sobras vinculadas ao programa recém-desinstalado
(detalhe não troca de programa, remoção valida o vínculo),
correspondência estrita de nome (só igualdade exata ou
Editor\Programa exato; sem contém-inteiro/sobreposição de tokens;
número solto faz parte do nome), item >10 GB ou pasta de
instalação inteira desmarcado com confirmação extra (caminho
completo + tamanho). Teste de regressão: sobras de A não listam
pasta de B. Quarentena: exclusão limpa somente-leitura de pastas
e arquivos, manifesto apagado por último (falha no meio não vira
órfã invisível), ListQuarantine reconcilia pastas sem manifesto
como operação órfã apagável, erros em português com orientação. Análise Cuidar: etapas reais
por checkbox com contagem/tempo, resultado com examinado por
etapa, Completa mais profunda que Rápida (perfis/caches,
Windows\Temp, todos atalhos, inicialização detalhada, todos
discos fixos), sem lentidão artificial. Navegadores detectados por pasta de
perfil (Chrome/Edge/Firefox/Brave/Opera/Opera GX/Vivaldi, só
instalados) com cache/cookies/histórico por navegador na análise
e na Limpeza; privacidade desmarcada, senhas fora.

## v1.2.3 — todos os discos, gráfico e apagar duplicados de vez

Tela Espaço lista todos os discos (fixos, removíveis, rede) como
cartões clicáveis com letra, rótulo, livre/total e barra de uso;
clicar analisa aquele disco (rede pede confirmação; sem acesso
mostra estado honesto). Análise com barra segmentada grande por
categoria + legenda/valores e rosca de uso com % livre no centro,
desenhada em WPF sem biblioteca externa; durante a varredura já
mostra livre/total e usado x livre. Duplicados ganham botão
vermelho "Apagar selecionados de vez" (confirmação de
irreversível, mesmas revalidações de caminho, Histórico sem
Desfazer) ao lado da quarentena. Modal de atualização com barra
de título no tema, subtítulo sem cortar e resumo de notas sem
markdown cru.

## v1.2.2 — links oficiais na tela de Drivers

Mapa de fabricantes em `Drivers.cs` ampliado: Razer, Logitech,
Realtek, Corsair, SteelSeries, HyperX, ASUS, GIGABYTE, MSI,
ASRock, Samsung, LG, Dell, HP, Lenovo, Creative, TP-Link,
Broadcom, Qualcomm, MediaTek, Western Digital, Seagate,
Kingston, Crucial/Micron, Elgato, Wacom, Sony (+ NVIDIA/AMD/
Intel) com botão "Site da <fabricante>" pra página oficial de
suporte/drivers, inclusive em item antigo. Microsoft/genérico
abre os drivers opcionais do Windows Update; fabricante
desconhecido abre o Gerenciador de Dispositivos. Nunca busca
genérica nem agregador de driver.

## v1.2.1 — ícone transparente, atualização automática e tarefas

Ícone refeito com fundo transparente (segmentação isnet-anime pro
cachorro/vassoura + escudo recortado da arte aprovada, sem cartão
claro, sem moldura): `icon-source.png` 1024×1024 e `app.ico`
multi-tamanho novos; lateral/barra de título mostram o mascote
direto sobre a cor do tema.

Novo `Updater.cs`: consulta a Release mais recente de
biduMandias/Bidu_Care na API do GitHub ao abrir (desligável em
Configurações > Atualizações) e no botão manual. Versão nova abre
modal no tema do app com notas resumidas; "Atualizar agora" baixa
o `BiduCare-Setup-<versão>.exe` da release pra
`%LOCALAPPDATA%\BiduCare\Updates`, confere tamanho e SHA-256
(digest do asset ou hash publicado nas notas), registra no
Histórico, fecha o app e roda o instalador (UAC normal, por cima,
preservando dados). Sem clique, nada baixa nem instala. Falha de
rede é silenciosa na verificação automática e avisada na manual.
É a primeira/única função de rede do app: sem conta, sem
telemetria.

Inicialização: tarefa agendada liga/desliga pelo `schtasks
/change /tn "<nome>" /disable|/enable` oficial (antes o
interruptor era travado e enganava). Erro do Windows reverte o
interruptor e mostra a causa em português; mudança vai pro
Histórico com Desfazer. ExitLag/Segurança do Windows seguem
protegidos; interruptor desabilitado ficou bem mais apagado.

## v1.2.0 — tela de Drivers segura

Novo `Drivers.cs` (sem WPF, testável): dispositivos relevantes
lidos via SetupAPI (`SetupDiGetClassDevs`/`EnumDeviceInfo`/
`GetDeviceRegistryProperty`) + chave da classe no registro
(`DriverVersion`/`DriverDate`/`ProviderName`) e código de
problema via `CM_Get_DevNode_Status` — sem COM dinâmico/WScript/
PowerShell. Selo âmbar "antigo" pra driver com mais de 3 anos
(nunca "desatualizado": sem base externa não dá pra afirmar que
existe mais novo), vermelho pra dispositivo com problema e
"não verificado" sem data legível. Ações só oficiais: drivers
opcionais do Windows Update (`ms-settings:windowsupdate-
optionalupdates`), Gerenciador de Dispositivos, backup com
`pnputil /export-driver` pra pasta escolhida (administrador),
ponto de restauração reusando o mecanismo existente e link
oficial NVIDIA/AMD/Intel só quando o fabricante é certo.
Backup/ponto registrados no Histórico (tipo `drivers`). Nada de
base de drivers de terceiros nem instalação automática.

## v1.1.0 — integração com o Windows Defender e ícone novo

Ícone novo aprovado (Bidu azul-claro com vassoura e escudo, estilo
HQ moderno): arte-fonte quadrada 1024×1024 em `icon-source.png`
(recorte da folha `bidu-apps-conceito-moderno.png`, cartão vertical
preservado sem distorção em canvas transparente), `app.ico`
multi-tamanho (16–256) no executável/instalador/atalhos e mascote
na barra lateral e na barra de título, nos três temas.

O Bidu Care não é antivírus: quem verifica é o Defender. Novo
`Defender.cs` (sem WPF, testável): estado lido do registro
(proteção em tempo real, `DisableAntiSpyware`, versão das
assinaturas em `Signature Updates`) e última varredura do log de
eventos do Defender (evento 1001), sem COM dinâmico/WScript/
PowerShell. Card no Painel com estado/assinaturas/última
verificação, botão "Verificar agora" disparando a varredura
rápida oficial (`MpCmdRun.exe -Scan -ScanType 1`, localizado na
pasta de plataforma mais nova em `%ProgramData%`, com reservas),
Cancelar via `-Scan -Cancel` (reserva: encerrar o filho), botão
"Abrir Segurança do Windows" e registro no Histórico (tipo
`defender`). Interpretação honesta dos códigos documentados:
0 = nenhuma ameaça pendente (nenhuma ou já resolvida), 2 =
ameaça não resolvida/ação necessária/erro, outro = desconhecido.
Defender desativado (outro antivírus pode ser o principal)
desabilita o botão com explicação.

## v1.0.1 — correção do crash de tema

Brushes de tema substituídos no dicionário de recursos (nunca mutados: os do XAML compilado chegam congelados) e consumidores em DynamicResource.

## Marco 5 — Espaço, temas e instalador (v1.0.0)

Tela Espaço: varredura somente leitura do C:\ (assíncrona, progresso,
Parar, reparse points nunca seguidos, pastas sem permissão puladas e
contadas), barra segmentada por categorias reais (Jogos/Vídeos/
Programas/Documentos/Temporários/Outros/Livre — classificação por
localização/extensão em `Space.cs`, o que não dá pra afirmar vai pra
Outros), maiores pastas distintas (fora raiz e primeiro nível) e
maiores arquivos com "Abrir pasta". Duplicados nas pastas do usuário
(Documentos/Downloads/Imagens/Vídeos/Área de Trabalho, ≥1 MB) por
tamanho + pré-hash + SHA-256 completo; cópia mais antiga = "manter",
extras selecionáveis, remoção só pra quarentena existente com
Desfazer no Histórico e revalidação dentro das pastas do usuário.

Temas Híbrido/Vibrante/Nativo de verdade: paletas em
`ThemeManager.cs` mutando os brushes de `App.xaml` (troca sem
reiniciar, sem duplicar telas; cores de estado iguais; logo grande
em Híbrido/Vibrante, menor no Nativo). Escolha salva em
`%LOCALAPPDATA%\BiduCare\settings.json` (`Settings.cs`, corrompido
volta ao Híbrido). ComboBox/TextBox ganharam template no tema
(corrige o seletor branco do Desinstalador nos três temas).

Instalador NSIS (`installer/BiduCare.nsi`, compilado com makensis na
VM Linux): elevação UAC, `C:\Program Files\Bidu Care`, Menu Iniciar,
atalho opcional na Área de Trabalho, entrada em Programas e
Recursos com desinstalador que preserva quarentena/histórico em
`%LOCALAPPDATA%\BiduCare` (apaga só se o usuário confirmar),
atualização por cima sem perder dados. Logs agora vão pra
`%LOCALAPPDATA%\BiduCare` (Program Files não é gravável). Sem
assinatura digital: SmartScreen pode avisar.

## Marco 4 — Desinstalador + sobras (v0.4.0, aprovado)

Tela Desinstalador: programas das chaves Uninstall (HKLM/WOW6432/HKCU,
componentes do sistema escondidos com toggle), busca/ordenação, detalhes,
ponto de restauração via SRSetRestorePoint (sem COM, toggle ligado,
falha avisada com opção de continuar), desinstalador oficial com a
interface dele (QuietUninstallString nunca usado; MsiExec /I vira /X),
confirmação pela entrada sumir do registro e reinício pendente bloqueia
a caça às sobras. Sobras só daquele programa (pasta de instalação,
AppData/ProgramData, atalhos órfãos, inicialização, tarefas/serviços
órfãos, chaves Software\<Editor>\<Programa> de correspondência forte),
com confiança Alta/Média (média desmarcada), saves desmarcados com
aviso e pasta só do editor fora. Remoção pra quarentena existente
(manifesto com Kind/IsDirectory/Extra); registro exportado pra .reg de
backup antes de apagar e reimportado no Desfazer (RestoreExtras);
serviço só com admin + confirmação à parte. Formatação pt-BR
consistente (Fmt/Num) e privacidade da Limpeza sem corte.

## Marco 3 — Inicialização (v0.3.0, aprovado)

Tela Inicialização de verdade: lista o que abre com o Windows (Run HKCU/
HKLM/WOW6432, pasta Inicializar do usuário e comum, tarefas de logon do
usuário lidas do XML em `C:\Windows\System32\Tasks`, sem COM), com impacto
estimado honesto, origem e interruptor pelo mecanismo oficial
StartupApproved — desativar não desinstala, não apaga a entrada e vale no
próximo login. Itens de sistema pedem administrador (botão de reiniciar
elevado, só com clique explícito); a tarefa do ExitLag (45 s após o login)
e a Segurança do Windows são protegidos e nunca alterados. Toda mudança
vai pro Histórico com Desfazer. Contagem do Painel/Resultado = só ativos.

## Marco 2 — limpeza com prévia e quarentena (v0.2.0, aprovado)

Tela Limpeza com categorias e prévia item a item (temporários do usuário,
cache de Chrome/Edge/Firefox; privacidade separada e desmarcada, senhas
nunca), quarentena de 7 dias em `%LOCALAPPDATA%\BiduCare\Quarantine` com
manifesto JSON, tela Histórico com Desfazer e aba Quarentena, resultado da
análise com ação "Revisar limpeza" e Painel com quarentena real, última
ação e maiores consumidores de RAM (só leitura).

Segurança do motor (`Cleanup.cs`, sem dependência de WPF): allowlist
estrita revalidada antes de tocar em cada arquivo, reparse points nunca
seguidos, arquivo em uso pulado e contado, temporários das últimas 24h
fora, restaurar nunca sobrescreve destino ocupado.

Testes de lógica em `~/workspace/bidu-care-tests/` (rodam na VM Linux):
varredura/idade/symlinks, quarentena/manifesto/restauração/conflito,
allowlist, apagar de vez, histórico e parser de atalhos `.lnk`.

## Marco 1 — esqueleto + leitura (v0.1.4, aprovado)

Janela com lateral e logo, tela Cuidar com botão Analisar animado, análise
somente leitura, tela de Resultado, Painel com dados reais do PC e
Configurações simples.

## Build

.NET 8 SDK. Sem pacotes externos (estilos próprios em `App.xaml`).

```bash
dotnet publish -c Release -r win-x64 --self-contained true \
  -p:EnableWindowsTargeting=true
```

Em Linux, `EnableWindowsTargeting=true` permite compilar o WPF; o exe só
roda no Windows.
