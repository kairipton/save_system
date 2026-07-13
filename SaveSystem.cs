using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using UnityEngine;

namespace SaveSystem
{
	/*
	============================================================
	SaveSystem - Unity 라이브 서비스용 버전 마이그레이션 세이브 시스템
	============================================================
	
	핵심 기능 및 특징:
		- 다중 슬롯 세이브 파일 관리
		- JSON 기반 데이터 직렬화 및 로컬 저장
		- 데이터 클래스 단위의 버전 관리 및 자동 마이그레이션
		- 어트리뷰트 + 리플렉션 기반의 자동 등록 구조로 새 SaveData 추가 시 시스템 코드 변경이 필요 없음
		- 데이터의 구조 변경시 마이그레이션 책임을 해당 데이터 클래스에 위임하여 데이터 버전 업그레이드를 순차적으로 처리
		- 데이터 클래스의 식별 key와 클래스명을 분리하여 클래스 작명 자유도 보장
	
	사용 흐름:
		1. SaveData를 상속한 클래스에 [SaveFileKey("키이름", 버전)] 부여
		2. InitNewData(), ParseData(), GetObjectData() 구현
		3. SaveFileLoader.MakeDefaultSaveFiles() 또는 Load()로 진입
		4. saveFile.Get<T>()로 데이터 접근
	
	마이그레이션 동작:
		V1 클래스의 ParseData()가 V2 인스턴스를 반환하면, 시스템이
		반환된 데이터의 버전을 보고 자동으로 다음 ParseData()를 호출.
		버전이 더 이상 올라가지 않을 때까지 반복.
	
	핵심 구성:
		- SaveFileLoader: 저장 데이터를 읽거나 쓰는데 사용.
		- SaveFileIO: SaveFileLoader에서 사용할 유틸리티 클래스
		- SaveFile: 각 저장 데이터 하나를 표현.
		- SaveData: 저장 데이터가 가진 데이터 클래스 하나를 표현.
	
	의존성:
		- Unity3D, Newtonsoft.Json
	============================================================
	*/


	#region Defs
	public enum SaveType
	{
		Unknown,
		Auto,
		Manual,
		Reset,
	}

	/// <summary>
	/// 세이브 데이터의 저장 key, 세이브 데이터의 버전을 나타냄.
	/// </summary>
	[AttributeUsage( AttributeTargets.Class )]
	public class SaveFileKeyAttribute : Attribute
	{
		/// <summary>
		/// 세이브 데이터의 key.
		/// key는 언제나 고정.
		/// key가 다르다면 다른 데이터로 취급 된다.
		/// </summary>
		public string	saveKey;

		/// <summary>
		/// 세이브 데이터의 버전.
		/// 버전을 체크해서 다음 버전의 데이터로 마이그레이션 할때 사용됨.
		/// </summary>
		public int		version;

		public SaveFileKeyAttribute(string saveKey, int version)
		{
			this.saveKey = saveKey;
			this.version = version;
		}
	}
	#endregion


	// ============================================================
	// 세이브 파일을 읽거나 쓸때 사용.
	// 세이브 파일을 사용 하려면 반드시 이 클래스를 거쳐야 함.
	// ============================================================
	#region Save File Loader
	/// <summary>
	/// 저장 파일을 읽거나 쓸때 사용함.
	/// </summary>
	[Serializable]
	public partial class SaveFileLoader
	{
	#if UNITY_EDITOR
		[UnityEditor.MenuItem( "Tools/Open SaveFile Folder", false, 0 )]
		public static void OpenSaveFileFolder()
		{
			if( Directory.Exists( SaveFolderPath ) == false )
			{
				Directory.CreateDirectory( SaveFolderPath );
			}

			UnityEditor.EditorUtility.OpenWithDefaultApp( SaveFolderPath );
		}
	#endif

		public SaveFile							Current				{ get; private set; }

		static string							SaveFolderPath		=> $"{Application.persistentDataPath}/Saves";

		public const string						SAVE_PREFIX_NAME	=
	#if UNITY_EDITOR
			"editorsave_";
	#else
			"save_";
	#endif

		/// <summary>
		/// 최대 세이브 파일 수
		/// 세이브 종류가 나뉨에 따라 3개가 최대
		///
		/// id 0: 자동 저장 세이브
		/// id 1: 수동 저장 세이브
		/// id 2: 새로 하기 세이브
		/// </summary>
		public const int						MAX_SAVE_COUNT		= 3;

		/// <summary>
		/// 모든 세이브 데이터의 타입 정보를 모아둔다.
		/// 
		/// key: 세이브 데이터 키
		/// value: 데이터 타입과 모든 버전
		/// </summary>
		Dictionary<string, List<(Type dataType, int version)>>	dataVersions;

		public SaveFileLoader()
		{
			Current = null;

			var allAtt = this.GetType().Assembly.GetTypes()
				.Where( x=> x.IsSubclassOf( typeof(SaveData) ) )
				.Where( x=> x.GetCustomAttribute<SaveFileKeyAttribute>() != null );


			// 데이터 타입과 어트리뷰트
			var allData = allAtt.Select( x=> (type:x, att:x.GetCustomAttribute<SaveFileKeyAttribute>()) );

			// 데이터 키 별로 타입과 버전 분류
			dataVersions = new Dictionary<string, List<(Type dataType, int version)>>();
			foreach( var data in allData )
			{
				if( dataVersions.ContainsKey( data.att.saveKey ) == false )
				{
					dataVersions.Add( data.att.saveKey, new List<(Type, int)>() );
				}
			}

			foreach( var c in allAtt )
			{
				var att = c.GetCustomAttribute<SaveFileKeyAttribute>();
				dataVersions[ att.saveKey ].Add( (c, att.version) );
			}
		}

		/// <summary>
		/// 로컬에 저장된 세이브파일 리스트를 가져옴
		/// </summary>
		public List<SaveFile> GetFiles()
		{
			return SaveFileIO.GetSaveFileString()
				.Select( x=> Load( x, false ) )
				.ToList();
		}

		/// <summary>
		/// 게임을 완전 처음 시작하는거라면 기본적인 세이브 파일을 새로 생성함
		/// 자동&수동&리셋 세이브 파일 3개 생성
		/// </summary>
		public void MakeDefaultSaveFiles(string gameVersion, DateTime saveDate)
		{
			// 0: 자동 저장
			Current = new SaveFile( 0, gameVersion, saveDate, saveDate );

			// 2: 새로하기를 위한 리셋용 저장
			new SaveFile( 2, gameVersion, saveDate, saveDate );
		}

		/// <summary>
		/// 세이브 파일이 있는지?
		/// </summary>
		public bool IsExistDefaultSaveFiles()
		{
			List<SaveFile> files = GetFiles();
			return files.Count >= 2;
		}

		/// <summary>
		/// 새로운 세이브 데이터를 생성하고 로컬에 저장
		/// </summary>
		public SaveFile MakeNewSave(int saveID, string gameVersion, DateTime saveDate)
		{
			if( GetFiles().Count > MAX_SAVE_COUNT )
			{
				return null;
			}

			return Current = new SaveFile( saveID, gameVersion, saveDate, saveDate );
		}

		/// <summary>
		/// 세이브파일 하나를 로드함
		/// </summary>
		public SaveFile Load(int saveID, bool fullInitialize=true)
		{
			if( SaveFileIO.ReadSaveFileString( saveID, out string json ) == true )
			{
				return Load( json, fullInitialize );
			}

			return null;
		}

		/// <summary>
		/// Json으로 세이브 데이터를 읽어옴
		/// </summary>
		public SaveFile Load(string json, bool fullInitialize=true)
		{
			try
			{
				SaveFile loadData = null;

				if( string.IsNullOrEmpty( json ) == false )
				{
					loadData = new SaveFile();
					loadData.saveInfo = new Dictionary<string, SaveData>();

					var rawData = JsonConvert.DeserializeObject<JObject>( json );

					// json에서 세이브파일의 기본정보를 뽑아옴
					rawData.TryGetValue<int>( nameof(loadData.SaveID), out var saveID );
					rawData.TryGetValue<string>( nameof(loadData.GameVersion), out var gameVersion );
					rawData.TryGetValue<string>( nameof(loadData.CreateDate), out var createDate );
					rawData.TryGetValue<string>( nameof(loadData.SaveDate), out var saveDate );

					if( DateTime.TryParse( createDate, out var createDateTime ) == false )
					{
						createDateTime = DateTime.Now;
					}
					if( DateTime.TryParse( saveDate, out var saveDateTime ) == false )
					{
						saveDateTime = DateTime.Now;
					}

					loadData.SetMetaData( saveID, gameVersion, createDateTime, saveDateTime );


					// true일 경우 실제 플레이 데이터까지 전부 초기화
					if( fullInitialize == true )
					{
						// 플레이 정보
						// 현재 저장된 플레이 데이터가 들어있음
						if( rawData.TryGetValue<JObject>( "saveInfo", out var saveData ) == false )
						{
							goto PARSE_END;
						}

						HashSet<string> loadedKey = new HashSet<string>();

						// 각 플레이 정보를 불러옴
						foreach( var key in saveData.GetKeys() )
						{
							// 키에 맞는 모든 데이터 타입과 버전
							dataVersions.TryGetValue( key, out var _dataInfo );

							// 로컬 파일에 저장된 json 데이터
							saveData.TryGetValue<JObject>( key, out var saveJson );

							// 로컬 파일의 데이터 버전
							if( saveJson.TryGetValue<int>( "DataVersion", out int dataVersion ) == false )
							{
								Debug.LogError( $"{key} -> DataVersion 파싱 실패" );
								continue;
							}

							// 저장된 데이터 버전과 맞는 데이터 타입을 가져옴
							(Type localDataType, int version) = _dataInfo.Find( x=> x.version == dataVersion );

							// 데이터 클래스 생성
							if( localDataType == null )
							{
								Debug.Log( $"{key} 타입 데이터가 없으므로 세이브 로드에서 무시됩니다." );
								continue;
							}

							// 로컬에 저장된 데이터 타입의 객체를 만듦
							var constructor = localDataType.GetConstructor( new Type[0] );
							SaveData targetData = (SaveData)constructor.Invoke( null );

							var targetJson = saveData[ key ];

							// 최신버전을 만날때 까지 파싱을 계속 해 나간다.
							// 저장되어 있는 데이터를 이용해 데이터를 읽어 나가되,
							// 읽어진 데이터가 구버전 데이터일 경우 최신 데이터가 될 때까지 반복적으로 파싱 한다.
							// 각 데이터들은 자신의 데이터 구버전 데이터일 경우 ParseData 메서드의 구현부로
							// 다음 버전의 데이터로 컨버팅 하여 리턴하는 구조로 작성 되어야 한다.
							int maxLoopCount = 100, currentLoop = 0;
							do
							{
								currentLoop++;

								// 현재 로드된 데이터의 버전
								int currVersion = targetData.DataVersion;

								// 로컬에 저장된 json 데이터로 파싱
								SaveData loadedData = targetData.ParseData( targetJson.ToString() );

								// 파싱된 데이터의 버전이 더 높다면 파싱된 버전의 데이터로 계속 진행한다.
								if( currVersion < loadedData.DataVersion )
								{
									targetData = loadedData;
									targetJson = JsonConvert.DeserializeObject<JObject>( JsonConvert.SerializeObject( targetData ) );

									Debug.Log( $"최신 버전이 아니므로 계속 파싱됨 -> {key} 파싱된 버전: {loadedData.DataVersion}" );
									continue;
								}

								// 파싱된 데이터 버전이 더 낮은 비정상적인 경우
								if( currVersion > loadedData.DataVersion )
								{
									targetData = loadedData;
									Debug.LogError( $"{key} 데이터의 버전이 로컬 데이터 버전보다 낮음. 파싱 중단: {loadedData.DataVersion}" );
									break;
								}

								// 파싱 필요 없음. 데이터 업데이트 끝
								else
								{
									targetData = loadedData;
									Debug.Log( $"파싱 끝. {key} 최선 버전: {loadedData.DataVersion}" );
									break;
								}

							}while( currentLoop <= maxLoopCount );


							// 성공적으로 초기화 된 데이터는 saveInfo에 저장
							loadData.saveInfo.Add( key, targetData );

							targetData.InitOnLoad();

							// 이 키는 로드 됨
							loadedKey.Add( key );
						}

						// 로드된 키 중에서 데이터가 없는 키가 있다면 새로 만든다.
						foreach( var pair in dataVersions )
						{
							if( loadedKey.Contains( pair.Key ) == false )
							{
								Debug.Log( $"데이터가 없으므로 새로 생성: {pair.Key}" );

								var latestDataTypeInfo = pair.Value.OrderBy( x=> x.version );
								if( latestDataTypeInfo.Equals( default ) == true || latestDataTypeInfo.Count() == 0 )
								{
									Debug.LogError( $"{pair.Key}의 데이터 타입을 찾을 수 없음." );
									continue;
								}

								var latestDataType = latestDataTypeInfo.LastOrDefault().dataType;
								var constructor = latestDataType.GetConstructor( new Type[0] );
								SaveData targetData = (SaveData)constructor.Invoke( null );

								loadData.saveInfo.Add( pair.Key, targetData );
								loadedKey.Add( pair.Key );
							}
						}

						Current = loadData;
					}
				}
				else
				{
					Debug.LogError( $"알 수 없는 이유로 세이브 파일 읽기 실패" );
					return null;
				}

				foreach( var pair in loadData.saveInfo ) pair.Value.InitOnAfterLoad( loadData.saveInfo );

				return loadData;
			}
			catch( FileNotFoundException e )
			{
				Debug.LogError( $"세이브 파일이 없음: {e}" );
			}
			catch( Exception e )
			{
				Debug.LogError( $"세이브 파일 로드중 문제 발생: {e}" );
			}

	PARSE_END:
			return null;
		}


		/// <summary>
		/// 현재 로드되어 있는 세이브파일 저장
		/// </summary>
		public void Save(params SaveType[] saveTo)
		{
			if( Current != null )
			{
				foreach( SaveType saveType in saveTo )
				{
					Current.WriteSaveData( saveType );
				}
			}
		}

		/// <summary>
		/// 지정된 세이브파일 삭제
		/// </summary>
		public void DeleteSaveData(int saveID)
		{
			SaveFileIO.CheckSaveFileDirectory( saveID, out string savePath );
			SaveFileIO.Delete( savePath );

			Current = null;
		}

		/// <summary>
		/// 세이브파일 언로드
		/// </summary>
		public void UnloadCurrent()
		{
			Current = null;
		}
	}
	#endregion



	// ============================================================
	// 세이브 파일을 읽거나 쓸때 사용할 유틸리티 클래스
	// SaveFileLoader에서 사용.
	// ============================================================
	#region Save File IO
	/// <summary>
	/// 세이브를 로컬에 쓰거나 읽어올때 사용
	/// </summary>
	public static class SaveFileIO
	{
		static string					SaveFolderPath		=> $"{Application.persistentDataPath}/Saves";

#if UNITY_EDITOR
		public const string				SAVE_PREFIX_NAME	= "editorsave_";
		public const string				OPTION_PREFIX_NAME	= "editoroption";
#else
		public const string				SAVE_PREFIX_NAME	= "save_";
		public const string				OPTION_PREFIX_NAME	= "option";
#endif

		/// <summary>
		/// 세이브 파일 이름
		/// </summary>
		public static readonly string[]	SaveFileNames			= new string[]
		{
			$"{SAVE_PREFIX_NAME}0.txt",
			$"{SAVE_PREFIX_NAME}1.txt",
			$"{SAVE_PREFIX_NAME}2.txt",
		};

		/// <summary>
		/// 옵션 파일 이름
		/// </summary>
		public static readonly string	OptionFileName			= $"{OPTION_PREFIX_NAME}.txt";

		/// <summary>
		/// 저장할 게임 세이브 데이터 파일명을 가져옴
		/// </summary>
		public static void CheckSaveFileDirectory(int saveID, out string saveOrLoadFilePath)
		{
			CreateSaveDirectoryIfNotExist();
			saveOrLoadFilePath = $"{SaveFolderPath}/{SAVE_PREFIX_NAME}{saveID}.txt";
		}

		/// <summary>
		/// 저장할 게임 옵션 데이터 파일명을 가져옴
		/// </summary>
		public static void CheckOptionFileDirectory(out string saveOrLoadFilePath)
		{
			CreateSaveDirectoryIfNotExist();
			saveOrLoadFilePath = $"{SaveFolderPath}/{OPTION_PREFIX_NAME}.txt";
		}

		/// <summary>
		/// 저장 폴더 체크 및 폴더가 없다면 새로 만듦
		/// </summary>
		public static void CreateSaveDirectoryIfNotExist()
		{
			if( Directory.Exists( SaveFolderPath ) == false )
			{
				Directory.CreateDirectory( SaveFolderPath );
			}
		}

		/// <summary>
		/// 게임 데이터 저장
		/// </summary>
		public static void WriteGame(int saveID, string json)
		{
			CheckSaveFileDirectory( saveID, out string savePath );
			Write( savePath, json );
		}

		/// <summary>
		/// 옵션 데이터 저장
		/// </summary>
		public static void WriteOption(string json)
		{
			CheckOptionFileDirectory( out string savePath );
			Write( savePath, json );
		}

		/// <summary>
		/// json을 텍스트 파일로 씀
		/// </summary>
		static void Write(string path, string json)
		{
			File.WriteAllBytes( path, Encoding.UTF8.GetBytes( json ) );
		}

		/// <summary>
		/// 옵션 파일이 존재 하는지?
		/// </summary>
		public static bool IsExistOptionFile() => File.Exists( $"{SaveFolderPath}/{OPTION_PREFIX_NAME}.txt" );

		/// <summary>
		/// 세이브 텍스트 파일에 쓰여진 string을 읽어옴
		/// 제대로 읽어왔다면 true 리턴
		/// </summary>
		public static bool ReadSaveFileString(int saveID, out string saveContent)
		{
			saveContent = string.Empty;
			CheckSaveFileDirectory( saveID, out string savePath );

			if( File.Exists( savePath ) == false )
			{
				Debug.LogError( $"세이브 파일({saveID}) 읽기 실패" );
				return false;
			}

			saveContent = Encoding.UTF8.GetString( File.ReadAllBytes( savePath ) );
			return true;
		}

		/// <summary>
		/// 옵션 텍스트 파일에 쓰여진 string을 읽어옴
		/// 제대로 읽어왔다면 true 리턴
		/// </summary>
		public static bool ReadOptionFileString(out string saveContent)
		{
			saveContent = string.Empty;
			CheckOptionFileDirectory( out string savePath );

			if( File.Exists( savePath ) == false )
			{
				Debug.LogError( $"옵션 파일 읽기 실패" );
				return false;
			}

			saveContent = Encoding.UTF8.GetString( File.ReadAllBytes( savePath ) );
			return true;
		}

		/// <summary>
		/// 지정 경로 파일 삭제
		/// </summary>
		public static void Delete(string path)
		{
			if( File.Exists( path ) == true )
			{
				File.Delete( path );
			}
		}

		/// <summary>
		/// 로컬에 저장된 세이브파일 리스트를 가져옴
		/// </summary>
		public static List<string> GetSaveFileString()
		{
			List<string> saveContents = new List<string>();

			CreateSaveDirectoryIfNotExist();

			string[] filePathes = Directory.GetFiles( SaveFolderPath, $"{SAVE_PREFIX_NAME}*.txt" );
		
			foreach( var path in filePathes )
			{
				string fileName = Path.GetFileName( path );

				string saveNumber = fileName.Replace( SAVE_PREFIX_NAME, string.Empty ).Replace( ".txt", string.Empty );

				// 잘못된 세이브 파일
				if( int.TryParse( saveNumber, out int saveID ) == false )
				{
					continue;
				}

				if( SaveFileIO.ReadSaveFileString( saveID, out string json ) == false )
				{
					continue;
				}

				saveContents.Add( json );
			} 

			return saveContents;
		}
	}
	#endregion



	// ============================================================
	// 세이브 파일 하나를 표현하는 클래스.
	// 세이브 ID, 게임 버전 등 저장 데이터의 기본적인 메타 정보와 함께
	// 게임에 사용되는 실질적인 게임 데이터를 포함함.
	// ============================================================
	#region Save File
	/// <summary>
	/// 세이브 파일 데이터 하나를 의미한다.
	/// 세이브 파일에는 클래스 단위로 구분된 세이버 데이터가 구성되어 있음.
	/// </summary>
	public class SaveFile
	{
		/// <summary>
		/// 세이브 파일 구분용
		/// </summary>
		public int								SaveID			{ get; private set; }

		/// <summary>
		/// 세이브 당시 게임 버전
		/// </summary>
		public string							GameVersion		{ get; private set; }

		/// <summary>
		/// 생성 날짜
		/// </summary>
		[HideInInspector]
		public DateTime							CreateDate		{ get; private set; }

		/// <summary>
		/// 세이브 당시 날짜
		/// </summary>
		[HideInInspector]
		public DateTime							SaveDate		{ get; private set; }


		/// <summary>
		/// 저장 데이터 정보
		/// 각 저장 데이터 구현에서 버전에 맞게 파싱 해야 함
		/// 
		/// key: save key
		/// value: 세이브 데이터 클래스
		/// </summary>
		public Dictionary<string, SaveData>		saveInfo;

		/// <summary>
		/// key: 세이브 데이터 키
		/// value: 데이터 타입과 모든 버전
		/// </summary>
		Dictionary<string, List<(Type dataType, int version)>>	dataVersions;

		public SaveFile(){ }

		/// <summary>
		/// 새로운 세이브 파일 데이터
		/// </summary>
		public SaveFile(int saveID, string gameVersion, DateTime createDate, DateTime saveDate)
		{
			InitAsNew( saveID, gameVersion, createDate, saveDate );
		}

		/// <summary>
		/// 세이브 데이터의 메타 데이터 설정
		/// </summary>
		public void SetMetaData(int saveID, string gameVersion, DateTime createDate, DateTime saveDate)
		{
			this.SaveID = saveID;
			this.GameVersion = gameVersion;
			this.CreateDate = createDate;
			this.SaveDate = saveDate;
		}

		/// <summary>
		/// 세이브 데이터 설정
		/// </summary>
		public void InitAsNew(int saveID, string gameVersion, DateTime createDate, DateTime saveDate)
		{
			SetMetaData( saveID, gameVersion, createDate, saveDate );

			// 모든 세이브 데이터 타입. 오래된 데이터 전부 포함
			var allAtt = this.GetType().Assembly.GetTypes()
				.Where( x=> x.IsSubclassOf( typeof(SaveData) ) )
				.Where( x=> x.GetCustomAttribute<SaveFileKeyAttribute>() != null );

			// 데이터 타입과 어트리뷰트
			var allData = allAtt.Select( x=> (type:x, att:x.GetCustomAttribute<SaveFileKeyAttribute>()) );

			// 데이터 키 별로 타입과 버전 분류
			dataVersions = new Dictionary<string, List<(Type dataType, int version)>>();
			foreach( var data in allData )
			{
				if( dataVersions.ContainsKey( data.att.saveKey ) == false )
				{
					dataVersions.Add( data.att.saveKey, new List<(Type, int)>() );
				}
			}

			foreach( var c in allAtt )
			{
				var att = c.GetCustomAttribute<SaveFileKeyAttribute>();
				dataVersions[ att.saveKey ].Add( (c, att.version) );
			}

			// 데이터 초기화
			saveInfo = new Dictionary<string, SaveData>();
			foreach( var info in dataVersions )
			{
				var latestData = info.Value.OrderBy( x=> x.version ).LastOrDefault();
				var constructor = latestData.dataType.GetConstructor( new Type[0] );
				var newData = constructor.Invoke( null ) as SaveData;
				if( newData == null )
				{
					Debug.LogError( $"{info.Key}를 새로 생성할 수 없음. 생성자가 없는거 아님?" );
					continue;
				}

				newData.InitNewData();
				if( saveInfo.ContainsKey( info.Key ) == false )
				{
					saveInfo.Add( info.Key, null );
				}

				saveInfo[ info.Key ] = newData;
			}

			// 로컬에 씀
			WriteSaveData();
		}

		/// <summary>
		/// 현재 세이브 데이터를 로컬에 저장
		/// </summary>
		public void WriteSaveData(SaveType saveTo=SaveType.Unknown)
		{
			SaveID = saveTo switch
			{
				SaveType.Auto    => 0,
				SaveType.Manual  => 1,
				SaveType.Reset   => 2,
				SaveType.Unknown or _ => this.SaveID
			};

			SaveFileIO.WriteGame( SaveID, ToString() );
		}

		public override string ToString() => JsonConvert.SerializeObject( this );
	}
	#endregion



	// ============================================================
	// SaveFile에서 취급하는 실제 게임 저장 데이터.
	// 각 데이터는 고유의 버전 정보를 가지고 있으며,
	// 데이터를 불러올때 최신 정보가 아닐 경우 최신 버전 데이터로 마이그레이션까지 구현 가능.
	// ============================================================
	#region Save Data
	/// <summary>
	/// 저장 파일이 가진 저장 데이터 하나를 표현.
	/// </summary>
	public abstract class SaveData : ISerializable
	{
		[JsonProperty( Order=0 )]
		public int						DataVersion
		{
			get
			{
				if( _dataVersion == -1 )
				{
					var att = GetType().GetCustomAttribute<SaveFileKeyAttribute>( true );
					if( att != null )
					{
						_dataVersion = att.version;
					}
				}

				return _dataVersion;
			}
		}
	
		int								_dataVersion	= -1;

		[NonSerialized]
		public static readonly JObject	EmptyData		= new JObject();

		public virtual void GetObjectData(SerializationInfo info, StreamingContext context)
		{
			// DataVersion도 추가해줘야 json으로 기록 된다.
			// 빼먹으면 데이터 버전이 기록 안됨
			info.AddValue( nameof(DataVersion), DataVersion );
		}

		/// <summary>
		/// 새로운 데이터 초기화
		/// 세이브파일이 처음 만들어질때 호출됨
		/// </summary>
		public abstract void InitNewData();

		/// <summary>
		/// 기존 데이터 로드시 호출됨
		/// </summary>
		public virtual void InitOnLoad() { }

		/// <summary>
		/// 세이브 데이터가 전부 로드 된 후 호출 됨
		/// </summary>
		public virtual void InitOnAfterLoad(Dictionary<string, SaveData> allSaveData) { }


		/// <summary>
		/// Json데이터 파싱.
		/// 최신버전 데이터인 경우 최신버전 타입 자신을 리턴하지만
		/// 이전버전 데이터는 다음 버전의 데이터를 만들어 리턴 해야 한다.
		/// </summary>
		/// <returns>이 데이터의 다음 버전 데이터를 리턴 하거나, 현재의 데이터를 리턴.</returns>
		public abstract SaveData ParseData(string rawJson);


		/// <summary>
		/// 데이터 암호화가 필요하다면 구현. (예: Anti-Cheat Toolkit)
		/// </summary>
		public virtual void Encrypt() { }
	}

	#endregion



	// ============================================================
	// SaveFile 클래스의 사용 편의를 위한 확장 메서드
	// ============================================================
	#region Save File Extension
	public static class __SaveFileExtension
	{
		/// <summary>
		/// 플레이 데이터를 가져옴.
		/// T의 SaveFileKeyAttribute.saveKey로 saveInfo를 조회한다.
		/// 어트리뷰트가 없는 경우 클래스명을 fallback으로 사용한다.
		/// </summary>
		public static T Get<T>(this SaveFile saveFile) where T : SaveData
		{
			if( saveFile == null ) return default;

			var att = typeof(T).GetCustomAttribute<SaveFileKeyAttribute>();
			string key = att != null ? att.saveKey : typeof(T).Name;

			if( saveFile.saveInfo.TryGetValue( key, out SaveData data ) == false )
			{
				return default;
			}

			return data as T;
		}
	}
	#endregion



	// ============================================================
	// JObject 클래스의 사용 편의를 위한 확장 메서드
	// ============================================================
	#region JObject Extension
	public static class __JObjectExtension
	{
		public static bool TryGetValue<T>(this JObject jObject, string propName, out T value)
		{
			value = default;
			if( jObject.TryGetValue( propName, out JToken? jt ) == false )
			{
				return false;
			}

			value = jt.ToObject<T>();
			return true;
		}

		public static ICollection<string> GetKeys(this JObject jObject)
		{
			var map = jObject.ToObject<IDictionary<string, JToken?>>();
			return map.Keys;
		}
	}
	#endregion
}

namespace SaveSystem.Data
{
	/// <summary>
	/// 게임 설정 데이터 예시 (단일 버전).
	///
	/// 마이그레이션 없이 단순하게 저장/로드되는 데이터 클래스의 구현 패턴을 보여준다.
	/// ParseData()는 자기 자신을 반환하므로 SaveFileLoader가 즉시 파싱을 종료한다.
	/// </summary>
	[SaveFileKey( "Settings", 1 )]
	[System.Serializable]
	public class ExampleSettingsData : SaveData
	{
		public float  bgmVolume;
		public float  sfxVolume;
		public string language;

		public ExampleSettingsData() { }

		/// <summary>
		/// ISerializable 역직렬화 생성자.
		/// JsonConvert.DeserializeObject&lt;ExampleSettingsData&gt;이 이 생성자를 호출한다.
		/// </summary>
		public ExampleSettingsData(SerializationInfo info, StreamingContext context)
		{
			bgmVolume = info.GetSingle( nameof(bgmVolume) );
			sfxVolume = info.GetSingle( nameof(sfxVolume) );
			language  = info.GetString( nameof(language)  );
		}

		public override void InitNewData()
		{
			bgmVolume = 1f;
			sfxVolume = 1f;
			language  = "ko";
		}

		public override SaveData ParseData(string rawJson)
		{
			return Newtonsoft.Json.JsonConvert.DeserializeObject<ExampleSettingsData>( rawJson );
		}

		public override void GetObjectData(SerializationInfo info, StreamingContext context)
		{
			base.GetObjectData( info, context );
			info.AddValue( nameof(bgmVolume), bgmVolume );
			info.AddValue( nameof(sfxVolume), sfxVolume );
			info.AddValue( nameof(language),  language  );
		}

		public override void Encrypt() 
		{ 
			// 필요시 여기에서 암호화 진행.
			// 예) Anti-Cheat Toolkit을 이용해 ObscuredFloat 같은 필드를 RandomingCryptoKey() 호출.
		}
	}



	/// <summary>
	/// ExamplePlayerData 버전 1.
	///
	/// 마이그레이션 시뮬레이션:
	///   exp와 gold를 int로 관리하다가 값 범위가 부족해 long으로 확장할 필요가 생긴 경우를 재현한다.
	///   ParseData()에서 V2 인스턴스를 생성해 반환하면 SaveFileLoader가 자동으로
	///   다음 버전 파싱을 이어받아 최신 데이터로 업그레이드한다.
	/// </summary>
	[SaveFileKey( "PlayerData", 1 )]
	[System.Serializable]
	public class ExamplePlayerDataV1 : SaveData
	{
		public int level;
		public int exp;
		public int gold;

		public ExamplePlayerDataV1() { }

		public ExamplePlayerDataV1(SerializationInfo info, StreamingContext context)
		{
			level = info.GetInt32( nameof(level) );
			exp   = info.GetInt32( nameof(exp)   );
			gold  = info.GetInt32( nameof(gold)  );
		}

		public override void InitNewData()
		{
			level = 1;
			exp   = 0;
			gold  = 0;
		}

		/// <summary>
		/// V1 JSON을 파싱한 뒤 V2로 마이그레이션해 반환한다.
		/// SaveFileLoader는 반환된 DataVersion이 더 높으면 파싱 루프를 계속 진행한다.
		/// </summary>
		public override SaveData ParseData(string rawJson)
		{
			var v1 = Newtonsoft.Json.JsonConvert.DeserializeObject<ExamplePlayerDataV1>( rawJson );

			var v2  = new ExamplePlayerDataV2();
			v2.level = v1.level;
			v2.exp   = v1.exp;
			v2.gold  = v1.gold;
			v2.gem   = 0;
			return v2;
		}

		public override void GetObjectData(SerializationInfo info, StreamingContext context)
		{
			base.GetObjectData( info, context );
			info.AddValue( nameof(level), level );
			info.AddValue( nameof(exp),   exp   );
			info.AddValue( nameof(gold),  gold  );
		}
	}



	/// <summary>
	/// ExamplePlayerData 버전 2 (현재 최신 버전).
	///
	/// 마이그레이션 시뮬레이션:
	///   V1 대비 변경 사항:
	///     - exp: int → long (값 범위 확장)
	///     - gold: int → long (값 범위 확장)
	///     - gem: int 신규 추가
	///   ParseData()는 자기 자신을 반환하므로 SaveFileLoader가 파싱 루프를 종료한다.
	/// </summary>
	[SaveFileKey( "PlayerData", 2 )]
	[System.Serializable]
	public class ExamplePlayerDataV2 : SaveData
	{
		public int  level;
		public long exp;
		public long gold;
		public int  gem;

		public ExamplePlayerDataV2() { }

		public ExamplePlayerDataV2(SerializationInfo info, StreamingContext context)
		{
			level = info.GetInt32( nameof(level) );
			exp   = info.GetInt64( nameof(exp)   );
			gold  = info.GetInt64( nameof(gold)  );
			gem   = info.GetInt32( nameof(gem)   );
		}

		public override void InitNewData()
		{
			level = 1;
			exp   = 0;
			gold  = 0;
			gem   = 0;
		}

		/// <summary>
		/// V2 JSON을 파싱해 자기 자신을 반환한다.
		/// 현재 최신 버전이므로 추가 마이그레이션 없음.
		/// </summary>
		public override SaveData ParseData(string rawJson)
		{
			return Newtonsoft.Json.JsonConvert.DeserializeObject<ExamplePlayerDataV2>( rawJson );
		}

		public override void GetObjectData(SerializationInfo info, StreamingContext context)
		{
			base.GetObjectData( info, context );
			info.AddValue( nameof(level), level );
			info.AddValue( nameof(exp),   exp   );
			info.AddValue( nameof(gold),  gold  );
			info.AddValue( nameof(gem),   gem   );
		}
	}
}

namespace SaveSystem.Data.Tests
{
	/// <summary>
	/// SaveSystem 동작 검증용 테스트 스크립트.
	/// 씬의 GameObject에 붙인 뒤 키보드로 각 시나리오를 실행한다.
	///
	/// Alpha1 - 시나리오 1: 저장/로드 라운드트립
	/// Alpha2 - 시나리오 2: V1 → V2 마이그레이션
	/// Alpha3 - 시나리오 3: 손상된 데이터 처리
	/// Alpha0 - 모든 세이브 파일 삭제 (테스트 초기화)
	/// </summary>
	public class SaveSystemTest : MonoBehaviour
	{
		void Update()
		{
			if( Input.GetKeyDown( KeyCode.Alpha1 ) ) RunTest1();
			if( Input.GetKeyDown( KeyCode.Alpha2 ) ) RunTest2();
			if( Input.GetKeyDown( KeyCode.Alpha3 ) ) RunTest3();
			if( Input.GetKeyDown( KeyCode.Alpha0 ) ) ClearAllSaveFiles();
		}

		// ── 경로 헬퍼 ────────────────────────────────────────────────────────────

		string SavesFolder => Application.persistentDataPath + "/Saves";
		string SaveFilePath(int saveID) =>
			SavesFolder + "/" + SaveFileLoader.SAVE_PREFIX_NAME + saveID + ".txt";

		// ── 시나리오 1: 저장/로드 라운드트립 ─────────────────────────────────────

		void RunTest1()
		{
			Debug.Log( "===== [Test 1] 저장/로드 라운드트립 시작 =====" );

			var loader = new SaveFileLoader();
			loader.MakeDefaultSaveFiles( "1.0.0", DateTime.Now );
			Debug.Log( "[Test 1] MakeDefaultSaveFiles 완료" );

			var playerData = loader.Current.Get<ExamplePlayerDataV2>();
			if( playerData == null )
			{
				Debug.LogError( "[Test 1] FAIL: Get<ExamplePlayerDataV2>() 반환값이 null" );
				return;
			}

			playerData.level = 5;
			playerData.exp   = 1000L;
			playerData.gold  = 500L;
			playerData.gem   = 10;
			Debug.Log( "[Test 1] 데이터 설정 완료 (level=5, exp=1000, gold=500, gem=10)" );

			loader.Save( SaveType.Auto );
			Debug.Log( "[Test 1] 저장 완료" );

			loader.UnloadCurrent();
			Debug.Log( "[Test 1] 언로드 완료" );

			loader.Load( 0 );
			Debug.Log( "[Test 1] 로드 완료" );

			var loaded = loader.Current.Get<ExamplePlayerDataV2>();
			if( loaded == null )
			{
				Debug.LogError( "[Test 1] FAIL: 로드 후 Get<ExamplePlayerDataV2>() 반환값이 null" );
				return;
			}

			bool pass = true;
			if( loaded.level != 5     ) { Debug.LogError( $"[Test 1] level 불일치 (expected=5, actual={loaded.level})"  ); pass = false; }
			if( loaded.exp   != 1000L ) { Debug.LogError( $"[Test 1] exp 불일치 (expected=1000, actual={loaded.exp})"   ); pass = false; }
			if( loaded.gold  != 500L  ) { Debug.LogError( $"[Test 1] gold 불일치 (expected=500, actual={loaded.gold})"  ); pass = false; }
			if( loaded.gem   != 10    ) { Debug.LogError( $"[Test 1] gem 불일치 (expected=10, actual={loaded.gem})"     ); pass = false; }

			Debug.Log( pass ? "[Test 1] PASS" : "[Test 1] FAIL: 위 항목 확인" );
		}

		// ── 시나리오 2: V1 → V2 마이그레이션 ────────────────────────────────────

		void RunTest2()
		{
			Debug.Log( "===== [Test 2] V1 → V2 마이그레이션 시작 =====" );

			// V1 형식 JSON을 직접 파일로 작성한다.
			// SaveFileLoader.Load()가 이 파일을 읽어 자동으로 V2로 업그레이드해야 한다.
			Directory.CreateDirectory( SavesFolder );
			string saveFilePath = SaveFilePath( 0 );

			string v1Json =
			@"{
			  ""saveID"": 0,
			  ""gameVersion"": ""1.0.0"",
			  ""createDate"": ""2024-01-01T00:00:00"",
			  ""saveDate"":   ""2024-01-01T00:00:00"",
			  ""saveInfo"": {
				""PlayerData"": {
				  ""DataVersion"": 1,
				  ""level"": 7,
				  ""exp"":   99999,
				  ""gold"":  50000
				}
			  }
			}";

			File.WriteAllBytes( saveFilePath, Encoding.UTF8.GetBytes( v1Json ) );
			Debug.Log( $"[Test 2] V1 JSON 파일 작성: {saveFilePath}" );

			var loader = new SaveFileLoader();
			loader.Load( 0 );
			Debug.Log( "[Test 2] Load(0) 완료" );

			if( loader.Current == null )
			{
				Debug.LogError( "[Test 2] FAIL: Load() 결과 Current가 null" );
				return;
			}

			var playerData = loader.Current.Get<ExamplePlayerDataV2>();
			if( playerData == null )
			{
				Debug.LogError( "[Test 2] FAIL: 마이그레이션 후 Get<ExamplePlayerDataV2>() 반환값이 null" );
				return;
			}

			bool pass = true;
			if( playerData.level != 7      ) { Debug.LogError( $"[Test 2] level 불일치 (expected=7, actual={playerData.level})"    ); pass = false; }
			if( playerData.exp   != 99999L ) { Debug.LogError( $"[Test 2] exp 불일치 (expected=99999, actual={playerData.exp})"    ); pass = false; }
			if( playerData.gold  != 50000L ) { Debug.LogError( $"[Test 2] gold 불일치 (expected=50000, actual={playerData.gold})"  ); pass = false; }
			if( playerData.gem   != 0      ) { Debug.LogError( $"[Test 2] gem 불일치 (expected=0, actual={playerData.gem})"        ); pass = false; }

			Debug.Log( pass ? "[Test 2] PASS" : "[Test 2] FAIL: 위 항목 확인" );
		}

		// ── 시나리오 3: 손상된 데이터 처리 ──────────────────────────────────────

		void RunTest3()
		{
			Debug.Log( "===== [Test 3] 손상된 데이터 처리 시작 =====" );

			Directory.CreateDirectory( SavesFolder );
			string saveFilePath = SaveFilePath( 0 );

			// 닫는 괄호가 누락된 의도적으로 깨진 JSON
			string brokenJson = "{ \"saveID\": 0, \"saveInfo\": { \"PlayerData\": { \"DataVersion\": 2 }";
			File.WriteAllBytes( saveFilePath, Encoding.UTF8.GetBytes( brokenJson ) );
			Debug.Log( "[Test 3] 손상된 JSON 파일 작성 완료" );

			var loader = new SaveFileLoader();
			loader.Load( 0 );
			Debug.Log( "[Test 3] Load(0) 완료 (에러 로그가 출력됐어야 함)" );

			if( loader.Current == null )
			{
				Debug.Log( "[Test 3] PASS" );
			}
			else
			{
				Debug.LogError( "[Test 3] FAIL: 손상된 데이터임에도 Current가 null이 아님" );
			}
		}

		// ── Alpha0: 테스트 초기화 ─────────────────────────────────────────────────

		void ClearAllSaveFiles()
		{
			if( Directory.Exists( SavesFolder ) )
			{
				string[] files = Directory.GetFiles(
					SavesFolder,
					SaveFileLoader.SAVE_PREFIX_NAME + "*.txt"
				);

				foreach( var file in files )
				{
					File.Delete( file );
				}
			}

			Debug.Log( "모든 세이브 파일 삭제됨" );
		}
	}
}