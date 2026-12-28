# Bidu Care

Limpeza e manutenção do Windows em português, num app só — sem conta, sem
telemetria, sem processo residente e sem promessa milagrosa de desempenho.

> **Baixar:** na página de [Releases](../../releases), pegue o
> `BiduCare-Setup-1.2.5.exe` (instalador) ou o zip portátil.

## O que ele faz

- **Cuidar** — botão Analisar com verificação somente leitura: temporários,
  cache dos navegadores que tu marcares (um checkbox por navegador
  detectado), inicialização, Defender, Windows Update, atalhos
  quebrados, privacidade e espaço em disco. Nada é apagado na análise.
- **Limpeza** — temporários e cache dos navegadores detectados (Chrome, Edge, Firefox, Brave, Opera, Opera GX, Vivaldi) com **prévia item
  a item** antes de apagar. Cookies e histórico ficam numa categoria separada,
  desmarcada por padrão. **Senhas nunca são apagadas.**
- **Quarentena e Histórico** — o que sai vai pra quarentena por 7 dias, com
  Desfazer. Toda ação fica registrada.
- **Inicialização** — o que abre com o Windows, com impacto estimado e
  interruptor pelo mecanismo oficial do sistema (tarefa agendada via
  `schtasks` oficial). Desativar não desinstala.
- **Desinstalador** — roda o desinstalador oficial do programa e depois caça
  as sobras (pastas, atalhos, tarefas, serviços e chaves de registro daquele
  programa), sempre com prévia item a item, ponto de restauração opcional e
  backup das chaves removidas.
- **Espaço** — todos os discos do PC como cartões clicáveis (fixos,
  removíveis e rede, com confirmação pra rede), gráfico visual do
  disco selecionado (barra segmentada por categoria com legenda e
  rosca de uso com % livre no centro), maiores pastas e arquivos, e
  duplicados nas pastas do usuário — pra quarentena com Desfazer ou
  apagar de vez, com confirmação.
- **Painel** — disco, memória (com os maiores consumidores de RAM),
  processador, tempo ligado e o estado do Windows Defender.
- **Defender** — o Bidu Care **não é antivírus**: quem verifica é o Windows
  Defender. O app mostra o estado da proteção e dispara a varredura rápida
  oficial dele pelo botão "Verificar agora".
- **Drivers** — lista os dispositivos com fabricante, versão e data do
  driver, sinalizando driver antigo (mais de 3 anos) e dispositivo com
  problema. **Não instala driver de banco de terceiros**: aponta pros
  drivers opcionais do Windows Update e pro site oficial do fabricante
  (Razer, Logitech, Realtek, NVIDIA, AMD, Intel e vários outros), com backup dos drivers instalados (pnputil oficial)
  e ponto de restauração antes de qualquer troca.
- **Atualização automática** — ao abrir (desligável em Configurações), o
  app consulta a Release mais recente aqui no GitHub e avisa se houver
  versão nova. Baixar e instalar é sempre com o seu clique, com
  conferência de tamanho e SHA-256 do instalador.
- **Três temas** — Híbrido, Vibrante e Nativo.

## Privacidade

A única conexão de rede do app é a verificação de atualização no GitHub
(dá pra desligar em Configurações > Atualizações). Sem conta, sem
telemetria e sem iniciar com o Windows. Histórico, quarentena e configurações ficam em
`%LOCALAPPDATA%\BiduCare`, no seu PC.

## Instalação

Requer **Windows 10 ou 11, 64 bits**. O instalador pede elevação (UAC) e
instala em `C:\Program Files\Bidu Care`, com atalho no Menu Iniciar e
desinstalador em Programas e Recursos (que preserva quarentena e histórico,
a menos que você peça pra apagar). Atualizar por cima não perde dados.

O instalador **não tem assinatura digital**, então o SmartScreen pode mostrar
um aviso na primeira execução: clique em **"Mais informações" → "Executar
assim mesmo"**. Os hashes SHA-256 dos arquivos estão nas notas de cada
release, pra conferência.

Prefere não instalar? O zip portátil roda direto da pasta extraída.

## Compilar

.NET 8 SDK, sem pacotes externos:

```bash
dotnet publish -c Release -r win-x64 --self-contained true
```

O instalador é um script NSIS em `installer/BiduCare.nsi`.

## Licença

Todos os direitos reservados por enquanto — o código está aqui pra leitura e
conferência. Se quiser usar de outro jeito, abra uma issue.
