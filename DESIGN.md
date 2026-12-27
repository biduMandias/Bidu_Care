# Bidu Care — DESIGN.md

Trabalho de cada tela: Cuidar decide o que analisar; Resultado mostra o que
foi achado sem apagar nada; Painel responde "como está o PC agora".
Vizinhos de categoria: Configurações do Windows, Gerenciador de Tarefas,
Revo/BleachBit. Diferença pro Controle Financeiro: navegação lateral fixa
com logo grande, botão circular de análise como assinatura, listas de
status em vez de grade de números financeiros.

## Tema Híbrido (marco 1)

- Fundo grafite azulado `#0E1622`, lateral `#0B121E`, superfície `#16222F`,
  borda 1px `#22344A`. Superfícies sólidas, sem gradiente/glass/glow
  (o brilho do botão Analisar é a única exceção, escolha de Fábio).
- Destaque ciano `#19C3E6` só em seleção, ação principal e anel do botão.
  Grafite+ciano é o padrão genérico de IA; aqui é escolha explícita de
  Fábio a partir dos mockups aprovados, com estrutura de ferramenta
  Windows (lateral, listas, barra de status) pra não virar dashboard.
- Estado: verde `#35D07F` ok, âmbar `#F5A623` atenção, vermelho `#E5484D`
  destrutivo. Iguais nos três temas futuros.
- Segoe UI; título 28, seção 16 semibold, corpo 14, secundário 12,5.
- Raio 6px controles, 8px contêineres. Linhas de lista com divisórias
  antes de cards; cards só nos 3 resumos do Painel.
- Ícones de traço simples 18px, monocromáticos; logo grande na lateral
  (escudo ciano com chave + "Bidu Care" branco), nunca encolhido.
- Movimento 120–200ms; botão gira no hover e vira progresso ao analisar;
  respeita o reduzir movimento do Windows.
- Textos diretos em português, sem slogan. Aviso diz o que aconteceu, o
  que não foi tocado e o próximo passo.
