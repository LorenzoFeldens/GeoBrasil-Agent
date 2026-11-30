# GeoBrasil Agent

[![CI](https://github.com/LorenzoFeldens/GeoBrasil-Agent/actions/workflows/ci.yml/badge.svg)](https://github.com/LorenzoFeldens/GeoBrasil-Agent/actions/workflows/ci.yml) [![Live APIs](https://github.com/LorenzoFeldens/GeoBrasil-Agent/actions/workflows/live-apis.yml/badge.svg)](https://github.com/LorenzoFeldens/GeoBrasil-Agent/actions/workflows/live-apis.yml)

Agente de IA em **.NET 8** que responde perguntas sobre qualquer lugar do Brasil a partir de um **CEP** ou do nome de uma cidade: quem mora lá, como estão a economia e a renda, o que existe por perto, quanto dinheiro federal chega ao município e como ele se compara com os vizinhos. Também desenha **gráficos** e **mapas** direto no chat.

Foi construído com o **[Microsoft Agent Framework](https://github.com/microsoft/agent-framework)** (`Microsoft.Agents.AI`). Cada API pública vira uma **ferramenta** (*tool*), e o modelo decide quais chamar e em que ordem:

```
"Qual o perfil de renda em torno do CEP 01310-100? Mostre num gráfico."
   │
   ├─ lookup_cep(01310-100)                        ViaCEP + BrasilAPI → São Paulo/SP, código IBGE 3550308, lat/long
   ├─ get_municipality_profile(3550308)            IBGE Localidades   → região imediata 350001 (39 municípios)
   ├─ list_immediate_region_municipalities(350001)
   ├─ get_socioeconomic_indicators([3550308, …])   IBGE Indicadores   → população, PIB per capita, salários, IDHM…
   └─ render_chart(horizontal_bar, …)              gráfico desenhado no chat
   ▼
Resposta com anos de referência, fontes e uma comparação com as cidades vizinhas
```

## Destaques

- **Chat web** com respostas em tempo real (*streaming*), histórico na sessão do navegador, gráficos e mapas.
- **15 ferramentas** sobre 5 fontes de dados públicas: ViaCEP, BrasilAPI, IBGE, Google Maps e Portal da Transparência.
- **Claude** (Anthropic) como modelo padrão, com OpenAI ou qualquer endpoint compatível como alternativa.
- **Honesto com os dados:** todo número vem com o ano de referência e a fonte, e o agente avisa quando o dado é do município inteiro e não do bairro.
- **51 testes automatizados** com APIs simuladas, incluindo o loop do agente com um modelo roteirizado.

## Ferramentas e exemplos de perguntas

### CEP e localização (ViaCEP, BrasilAPI, IBGE Localidades): sem chave

| Ferramenta | O que faz | Exemplos de perguntas |
|---|---|---|
| `lookup_cep` | Converte um CEP em endereço, bairro, cidade, UF, DDD, coordenadas e código IBGE | *"Onde fica o CEP 97010-000?"* · *"Qual o DDD do CEP 30130-010?"* |
| `search_municipality` | Encontra municípios pelo nome (ignora acentos) e devolve o código IBGE | *"Me fale sobre Sao Jose dos Campos."* · *"Existe uma cidade chamada Esperança na Paraíba?"* |
| `get_municipality_profile` | Mostra a divisão territorial do município: UF, região, meso/microrregião e regiões imediata e intermediária | *"A que região intermediária pertence Santa Maria?"* · *"Em que mesorregião fica Campinas?"* |
| `list_immediate_region_municipalities` | Lista as cidades da mesma região geográfica imediata, que compartilham empregos, serviços e deslocamentos | *"Quais municípios fazem parte da região de Curitiba?"* · *"Quem são os vizinhos de Pelotas?"* |

### Indicadores socioeconômicos (IBGE Indicadores): sem chave

| Ferramenta | O que faz | Exemplos de perguntas |
|---|---|---|
| `get_socioeconomic_indicators` | 17 indicadores para até 12 cidades de uma vez, cada um com ano e fonte | *"Qual a população e o perfil de renda em torno do CEP 01310-100?"* · *"Compare o IDHM de Recife, Olinda e Jaboatão."* |
| `rank_municipalities` | Ordena todas as cidades de um estado por um indicador | *"Quais as 10 cidades mais populosas do Rio Grande do Sul?"* · *"Quais os 10 municípios com menor IDHM da Bahia?"* |
| `get_indicator_history` | Série histórica de um indicador para até 8 cidades | *"Como evoluiu o PIB per capita de Porto Alegre desde 2010?"* · *"A população estimada de Manaus cresceu desde o Censo 2022?"* |

Os 17 indicadores são:
- **População:** Censo 2022, estimativa mais recente, área, densidade e idade mediana.
- **Economia e renda:** PIB per capita (2023), salário médio formal (2024), população ocupada, número de empresas, população com renda de até ½ salário mínimo e dependência de transferências.
- **Desenvolvimento:** IDHM, escolarização de 6 a 14 anos, IDEB (anos iniciais e finais), mortalidade infantil e esgotamento sanitário.

### Google Maps: requer `GOOGLE_MAPS_API_KEY`

| Ferramenta | O que faz | Exemplos de perguntas |
|---|---|---|
| `geocode_address` | Coordenadas e endereço de qualquer local. Também completa as coordenadas que faltam no `lookup_cep` | *"Onde fica o Mercado Público de Porto Alegre?"* · *"Quais as coordenadas da UFSM?"* |
| `find_nearby_places` | Lugares de uma categoria num raio, do mais próximo ao mais distante, com avaliação | *"Quais escolas existem a até 1 km do CEP 97010-000?"* · *"Tem farmácia e supermercado perto do CEP 01310-100?"* |
| `compute_route` | Distância e tempo de viagem de carro (com trânsito), transporte público, a pé ou de bicicleta | *"Quanto tempo leva de ônibus do CEP 01310-100 até o Aeroporto de Congonhas?"* · *"Qual a distância a pé da Praça Saldanha Marinho até a UFSM?"* |
| `show_map` *(só no chat web)* | Mostra um mapa no chat com o ponto de referência e até 15 marcadores numerados | *"Mostre no mapa as farmácias a até 1 km do CEP 01310-100."* · *"Coloque num mapa os hospitais perto do centro de Pelotas."* |

Categorias aceitas pelo `find_nearby_places`: escolas, universidades, hospitais, clínicas, farmácias, supermercados, transporte público, parques, restaurantes, bancos, polícia, academias e shoppings.

### Portal da Transparência (CGU): requer `PORTAL_TRANSPARENCIA_API_KEY`

| Ferramenta | O que faz | Exemplos de perguntas |
|---|---|---|
| `get_social_programs` | Novo Bolsa Família, BPC e Pé-de-Meia no município: valor pago e número de beneficiários | *"Quantas famílias recebem Bolsa Família em Santa Maria e quanto isso representa da população?"* · *"Quanto foi pago de BPC em Pelotas no último mês disponível?"* |
| `get_federal_transfers` | Transferências federais ao município num mês, por área (saúde, educação…) e por tipo | *"Quanto a União transferiu para Santa Maria em setembro de 2025, por área?"* · *"Mostre um gráfico de pizza das transferências federais para Recife em agosto de 2025."* |
| `get_federal_agreements` | Convênios federais do município nos últimos N anos: totais, situação e os 5 maiores com o objeto | *"Quais os maiores convênios federais de Pelotas nos últimos 3 anos?"* · *"Quantos convênios Santa Maria tem em execução?"* |

> O Portal da Transparência cobre **apenas o governo federal** e publica com 1 a 2 meses de atraso. Folha de pagamento e salários de servidores municipais ficam no portal de transparência de cada prefeitura e não estão nesta API.

### Gráficos: só no chat web

| Ferramenta | O que faz | Exemplos de perguntas |
|---|---|---|
| `render_chart` | Desenha um gráfico com os dados obtidos pelas outras ferramentas. Tipos: barras, barras horizontais, barras empilhadas, linha, área, pizza, rosca e radar | *"Mostre um gráfico da população das 10 cidades mais populosas do RS."* · *"Gráfico de linha do PIB per capita de Porto Alegre, Curitiba e Florianópolis."* · *"Faça um radar comparando IDHM, IDEB e saneamento de Campinas e Sorocaba."* |

Cada gráfico tem tooltip com números no formato brasileiro, uma visão em tabela, download em PNG e modo claro/escuro.

### Uma pergunta que usa todas as fontes

> *"Para o CEP 97010-000: qual a população e o PIB per capita da cidade, quantas famílias recebem Bolsa Família, quais as farmácias a até 1 km (no mapa) e quanto tempo leva de ônibus até a UFSM?"*

## Como rodar

**Pré-requisito:** [.NET 8 SDK](https://dotnet.microsoft.com/download).

### 1. Configure o modelo

**Claude (padrão):** crie uma chave em [console.anthropic.com](https://console.anthropic.com). Ela começa com `sk-ant-api03-`. O modelo padrão é `claude-opus-5-5`.

```powershell
$env:ANTHROPIC_API_KEY = "sk-ant-api03-..."
$env:ANTHROPIC_MODEL = "claude-sonnet-5-5"     # opcional
```

**OpenAI ou endpoint compatível (Ollama, GitHub Models, OpenRouter…):**

```powershell
$env:OPENAI_API_KEY = "sk-..."
$env:OPENAI_MODEL = "gpt-4.1-mini"             # opcional
$env:OPENAI_BASE_URL = "http://localhost:11434/v1"   # opcional
$env:LLM_PROVIDER = "openai"                   # só se as duas chaves estiverem definidas
```

### 2. Ative as fontes opcionais (se quiser)

```powershell
$env:GOOGLE_MAPS_API_KEY = "AIza..."
$env:PORTAL_TRANSPARENCIA_API_KEY = "..."
```

- **Google Maps:** no Google Cloud Console, ative a **Geocoding API**, a **Places API (New)**, a **Routes API** e a **Maps Static API**. É preciso ter o faturamento ativo; a cota gratuita mensal cobre uso pessoal. Restrinja a chave a essas quatro APIs. A chave fica só no servidor: as imagens de mapa passam por `/api/maps/static`, então o navegador nunca a vê.
- **Portal da Transparência:** a chave é gratuita e chega por e-mail depois do [cadastro](https://portaldatransparencia.gov.br/api-de-dados/cadastrar-email).

Ferramentas sem chave configurada simplesmente não são oferecidas ao modelo. Para ver quais fontes estão ativas, passe o mouse sobre o selo do modelo, no canto superior direito do chat.

### 3. Execute

**Chat web (recomendado):** abre em http://localhost:5080.

```powershell
dotnet run --project src/GeoBrasil.Web
```

**Chat no terminal:** sem gráficos nem mapas.

```powershell
dotnet run --project src/GeoBrasil.Cli
```

**Só as ferramentas, sem modelo:** útil para testar as APIs.

```powershell
dotnet run --project src/GeoBrasil.Cli -- --check 01310-100
```

### Usando o chat web

- **Enter** envia e **Shift+Enter** quebra a linha. O botão ■ interrompe a resposta.
- Peça um gráfico com palavras como *"gráfico"* ou *"mostre num gráfico de pizza"*, e um mapa com *"no mapa"*.
- O histórico vale para a aba do navegador: recarregar a página mantém a conversa e **Nova conversa** recomeça. As conversas ficam na memória do servidor e somem quando ele reinicia ou depois de 2 horas sem uso.

## Testes

```powershell
dotnet test --filter "Category!=Live"   # testes offline, sem chaves (os mesmos do CI)
dotnet test --filter "Category=Live"    # chamam ViaCEP, BrasilAPI e IBGE de verdade
```

O **CI** roda os testes offline a cada push e pull request. Os testes **Live** rodam uma vez por dia no GitHub Actions e avisam se uma API pública mudou de formato.

- **Clientes de API** com HTTP simulado: normalização de CEP, fallback ViaCEP → BrasilAPI → Google, códigos IBGE de 6 e 7 dígitos, valores em formato brasileiro (`1.234,56`), mês mais recente com dados no Portal, erros legíveis do Google e do Portal.
- **Agente:** o loop real do Agent Framework roda com um modelo roteirizado no lugar do LLM, para verificar os schemas das ferramentas, a execução das chamadas e o retorno dos resultados.
- **Claude:** o adaptador oficial do SDK da Anthropic é testado contra uma API simulada, conferindo as ferramentas, as instruções e o *fallback* no corpo da requisição.
- **Chat web:** o *streamer* emite os eventos `tool`, `chart`, `map` e `text` na ordem certa e grava a transcrição usada para redesenhar a conversa.
- **Gráficos e mapas:** validação de tipos, séries, fatias e marcadores.
- **APIs reais (Live):** um CEP conhecido no ViaCEP/BrasilAPI e o perfil e os indicadores de Santa Maria no IBGE.

## Estrutura

```
src/GeoBrasil.Core/               compartilhado pelo terminal e pela web
  ModelFactory.cs                 escolhe Claude ou OpenAI e monta o agente
  ToolFactory.cs                  monta as ferramentas; as opcionais ligam com a chave
  AgentInstructions.cs            instruções do agente (encadeamento, anos, granularidade, gráficos)
  Tools/TerritoryTools.cs         as 15 ferramentas expostas ao modelo
  Clients/CepClient.cs            ViaCEP + BrasilAPI
  Clients/IbgeClient.cs           IBGE Localidades + Indicadores, rankings, séries históricas
  Clients/GoogleMapsClient.cs     Geocoding, Places (New), Routes, Maps Static
  Clients/TransparenciaClient.cs  programas sociais, transferências, convênios
  Charts/ChartSpec.cs, MapSpec.cs especificação e validação de gráficos e mapas
src/GeoBrasil.Cli/                chat no terminal e modo --check
src/GeoBrasil.Web/                chat web (ASP.NET Core minimal API + server-sent events)
  ChatStreamer.cs                 atualizações do agente → eventos text, tool, chart, map, error, done
  Conversations.cs                sessões em memória + transcrição
  wwwroot/                        index.html, app.css, app.js (Chart.js, marked e DOMPurify via jsDelivr)
tests/GeoBrasil.Tests/
```

## Limitações

- Os indicadores do IBGE são **municipais**. Um CEP aponta uma rua, mas os números valem para a cidade inteira.
- Os indicadores vêm de anos diferentes (Censo 2022, PIB 2023, CEMPRE 2024, IDHM 2010), e o agente informa o ano de cada um.
- O Portal da Transparência cobre apenas o **governo federal**.
- As contagens do Google Places têm limite de 20 resultados por busca.

## Próximos passos

- Dados por **setor censitário** do Censo 2022, para chegar ao nível do bairro.
- Contagem de servidores federais por órgão (`/servidores/por-orgao` do Portal da Transparência).
- Cache das respostas das APIs e conversas persistidas em SQLite.
- Expor as ferramentas como um **servidor MCP**.
